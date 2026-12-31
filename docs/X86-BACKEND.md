# An in-house x86-16 back end for the SSA IR

## Why this exists

The instruction scheduler (`Assembler.RunSchedule`, docs/PB36-OPTIMIZER.md) reorders the
*final* byte stream and is correct, on-pipeline and verified — but it is structurally
limited: the scalar codegen is **AX-centric**, so independent statement chains
serialise through `AX` and the scheduler rarely has anything to interleave. The two
walls that block register reassignment at the byte level are:

1. **Free-register proof.** Renaming a value to a free register is sound only if that
   register is dead across the value's lifetime; at the byte level a window is bounded
   by barriers where *every* register is conservatively live-out, so without external
   liveness the only provably-free targets are registers redefined later in the same
   window — which never happens in the exact AX-serial code the rename must fix.
2. **Length-changing re-encoding.** The scalar codegen emits accumulator short forms
   (`MOV AX,imm`=`B8`, `ADD AX,imm`=`05`); renaming `AX`→`BX` turns `ADD AX,imm` into
   the modrm form `81 /0`, one byte longer — so a rename is not length-preserving and
   forces the window and every later label/fixup to be re-laid-out.

Both walls **dissolve at a virtual-register asm-IL layer**: SSA gives precise liveness
for free (wall 1 gone), and register choice happens *before* final encoding so the
emitter picks the right form once with no relayout (wall 2 gone). AX-serialisation is
gone because each independent value is its own virtual register. This is the proper
home for register reassignment + interleaving, and it is how every production compiler
is structured.

## Architecture decision (2026-06-24)

**Both targets.** Keep the existing `LlvmEmitter` path (AST → SSA IR → optimise →
`.ll` → real LLVM → x86-64/ARM/…) for modern targets — it already gets register
allocation for free. **Build an in-house x86-16 back end off the same SSA IR** for the
16-bit DOS target, which `llc` does not serve. The SSA IR (`PowerBasic.Compiler/Ir/`)
is the shared source for both.

### Phase ordering — settled: optimise (allocate) *late*

The doubt was "for clever inlining you need register pressure in advance, or optimise
at a later stage." Resolution, as in LLVM/GCC: **inline early at the IR level on
size/frequency heuristics; allocate registers late, after instruction selection, with
spilling to absorb pressure.** Register pressure is at most a second-order tuning input
to the inliner's cost model — never a correctness prerequisite. The two phases cannot
both be first; the universal answer is inline-early / allocate-late.

## Pipeline

```
source → AST
       → typed SSA IR          [mem2reg, inline, SCCP, GVN, instcombine, LICM, DCE]   ← BUILT (Ir/)
       → instruction selection → x86-16 MachineFunction with VIRTUAL registers        ← STAGE 1-2
       → machine transforms (SPEED loop rotation, encoding idioms)                    ← STAGE 2b
       → instruction scheduling on virtual-register machine instructions              ← STAGE 6
       → liveness / live intervals                                                     ← STAGE 3
       → linear-scan register allocation (vreg → AX/BX/CX/DX/SI/DI, spill on pressure) ← STAGE 4  ★ reassignment
       → Assembler → machine code                                                      ← EXISTS (Asm/)
```

The existing SSA IR middle-end and the `Assembler` are the fixed bookends. Scheduling runs before
allocation so the scheduler can still see independent virtual chains. Calls and any instruction
with explicit physical clobbers are barriers: allocation has not yet chosen physical registers, so
moving virtual work into a pinned-register sequence could overwrite a prepared argument or result.

## The SSA IR foundation (accurate map — `PowerBasic.Compiler/Ir/`)

- **Instructions are values** (`IrInstruction : IrValue`); use-def via object refs.
  `value.Users` is the intrusive use-list; an operand that `is IrInstruction` is its def.
- **Instruction set** (`IrInstructions.cs`): `IrBinary`(`IrBinaryOp`: Add/Sub/Mul/SDiv/
  UDiv/SRem/URem/And/Or/Xor/Shl/LShr/AShr + FAdd/FSub/FMul/FDiv), `IrCmp`(`IrCmpPred`:
  Eq/Ne/Slt/Sle/Sgt/Sge/Ult/Ule/Ugt/Uge + Fo*), `IrCast`(`IrCastOp`: Trunc/ZExt/SExt/
  FP*/IntToPtr/PtrToInt/BitCast), `IrAlloca`(type, Count), `IrLoad`(ptr), `IrStore`
  (value, ptr), `IrGep`(byte-offset or element-indexed), `IrPhi` (lead the block,
  `IncomingBlocks` aligned with operands), `IrSelect`(cond,t,f), `IrCall`(callee, args),
  `IrBr`, `IrCondBr`(i1 cond), `IrSwitch`(cases), `IrRet`, `IrUnreachable`.
- **Values** (`IrValue.cs`): `IrConstantInt`(long Value, ZeroExtended), `IrConstantFloat`,
  `IrNullPtr`, `IrUndef`, `IrArgument`(Index), `IrGlobalVariable`(ValueType, Bytes?,
  IsZeroInitialized), `IrFunction`.
- **CFG** (`IrFunction.cs`/`IrBasicBlock.cs`): `fn.Blocks` (def order), `fn.Entry`,
  `block.Instructions`, `block.Phis`, `block.Terminator`, `block.Successors`/
  `Predecessors`. `IrDominators.Build(fn)` → `ReversePostorder` (entry first),
  `ImmediateDominatorOf`, `Dominates`, `FrontierOf` — reuse for liveness.
- **Types** (`IrType.cs`): `Kind` ∈ {Void, Int, Float, Ptr} + `Bits`. Canonical I1/I8/
  I16/I32/I64, F32/F64/F80, Ptr (pointer width is a *target* property → 16-bit here).
  `IrTypeMapper.TryMap(PbType)` maps scalars; returns false for string/array/UDT/ptr.
- **Lowering** (`IrLowering.cs`): `TryLowerMainBody` / `TryLowerModule` → null if
  unsupported. Covers scalar/array/record assign, IF/FOR/DO/SELECT, CALL (BYVAL scalar
  / BYREF-as-ptr), GOTO/GOSUB, PRINT/INPUT/file/DATA via runtime calls, MID$, arithmetic/
  comparison/cast/intrinsic expressions, strings as handle pointers. **Unsupported (throws
  `IrLoweringException`):** dynamic arrays, UDT-array fields, non-scalar params, inline
  asm, unlisted intrinsics. A program either fully lowers or the backend declines it.
  Error handling (ON ERROR/RESUME) lowers AND routes for a module body - see "Emitting the
  error handler" below. A PROCEDURE that arms one is still excluded, because the direct
  path saves and restores the caller's handler triple around such a body.

### Emitting the error handler

`ON ERROR` is the one construct that cannot be a runtime call. Arming a handler captures the
**current** frame - the `BP` and `SP` that `rt_raise` restores before it jumps - so a `CALL` would
capture its own. The lowering therefore emits intrinsics (`rt_onerr_arm`, `rt_onerr_disarm`,
`rt_onerr_resume_next`, `rt_err_clear`, `rt_resume_mark`, `rt_resume_same`, `rt_resume_next`) and
`InstructionSelector.SelectErrorHandlerIntrinsic` expands each into the same few `MOV`s the direct
emitter writes inline. Three pieces of machinery make that possible:

- `MOperand.BlockOffset` - the offset of a basic block's own label, the machine form of the IR's
  `blockaddress`. No other operand names a point in this function's own code, because every other
  transfer of control *is* an instruction.
- `MOpcode.JmpIndirect` - `RESUME` and `RESUME NEXT` go back to a statement the *fault* chose, so the
  destination is a value the runtime latched rather than a label anything here can name. `BP` and `SP`
  are reloaded from the cells latched with it first, since the statement can be in another procedure.
- `IrUnreachable` as a terminator, accepted only when the block already ends in one - which it does
  after the indirect jump that never returns.
- **Wiring** (`pbc/Driver.cs` `--emit-llvm`): `TryLowerModule` → `IrPassManager.Standard()`
  `.RunOnModule` → `Inliner.Run` → re-run → `IrVerifier.Verify` → emit. The new backend
  slots a lowering pass in the same spot, after optimisation, before emission.

#### Unwinding

A handler in a caller is reached by restoring that caller's `BP` and `SP` (at `RESUME <label>` where the
handler could still have resumed inside a procedure, #965), so the procedures in between never return and their release code never runs. PBC 3.50 still gives their strings and arrays back
(#984: 0 bytes used after 1000 rounds each of a local string, a string array, a `BYVAL` string, a
function result and an `EXIT FAR`). `IrLowering.Unwind.cs` and `DosRuntime.Unwind.cs` do it with a chain
of records:

- Each procedure that owns strings or dynamic arrays has a record on its frame: `+0` the previous
  record, `+2` the near address of its releasing function `<name>.unwind`, then the cells that function
  reads. `rt_unwind_push` links it after the cells are initialised, and `rt_unwind_pop` unlinks it at
  the head of the return path.
- The owned cells live in the record itself (#1009): the string slots and each released array's live
  flag, data segment, size and handed-over block become words of the record (`IrAlloca.IsUnwindRecord`),
  and the procedure reaches them as constant `IrGep`s of it, which the selector addresses as plain frame slots
  (`InstructionSelector.FrameWord`). A cell that cannot move, such as a lambda's capture record, is
  listed by address instead. The record is zeroed word by word: `IrSlotInitialization.NeedingZeroWords`
  zeroes only the words some path can read before writing them, and `rt_unwind_push` does not count
  as a read. Every owned cell is therefore either zero or valid at any point an error can fire,
  including between its first and second write under `RESUME NEXT` (`UnwindReleaseTests`).
- The record costs 21 bytes to link and unlink (`UnwindRecordSizeTests`: a procedure that owns nothing
  pays nothing); what remains is the cells' residency in memory where an error can strike. Between two
  such places a cell need not be there (`UnwindCellResidency`, #1020): a cell known to hold a constant is
  not read back, and a write no error and no load can see is not made. That leaves 2 bytes for a string
  and 36 for an array on top of the link, where every write and read in memory cost 17 and 81.
- `rt_raise`, a bare `EXIT FAR` and a non-local event `RETURN` call `rt_unwind_to` with the stack
  pointer they are about to restore. The stack grows down, so every record below that address belongs to
  an abandoned frame. The handler's own procedure keeps what it owns, because its record is above.
- The releasing function is ordinary IR and shares its code with the return path. It takes no argument
  (`rt_unwind_record` names the record), because the runtime calls it.
- A dynamic array handed to a procedure is described by a block the call passes, which the caller reads
  back behind the call - and an error skips that. So a procedure an error can land in flags its calls that
  hand arrays over and reads their blocks back at the landing (`IrLowering.ArrayHandover.cs`, #1003), and a
  releasing function reads the block of a call that was still running. An array parameter passed on hands
  over the block it came in, so the frames in between have nothing to pass back.
- Only a program that arms a handler or uses `TRY`, `ARENA` or `EXIT FAR` pays for this
  (`IrLowering.NeedsUnwindRecords`). A `$COMPILE UNIT` links no records, and neither do the flat targets.

## Machine IR (Stage 1)

A target-level IR over virtual registers, distinct from the SSA IR. Sketch:

- `MReg` — a register operand: either a virtual id (`v0, v1, …`, unbounded) or a physical
  `Reg` (`AX..DI`, or target-gated `EAX..EDI`), plus a size (byte/word/dword). Allocation
  rewrites virtual → physical while preserving those aliases as one register-file slot.
- `MOperand` — `MReg` | immediate | memory (`[base+index*scale+disp]`, base/index are
  `MReg`, plus an optional **segment**) | label/global | stack-slot (for spills and allocas).
  **segment cell**: a runtime word holding the segment the address is relative to, for the one
  memory that is not the program's own (the string heap at `rt_strseg`, an arena's arrays at
  `rt_arrseg`). A dynamic array's element carries its segment in a register instead — docs/IR.md. The emitter reloads `ES` from that cell
  immediately before the access and prefixes the operand with `ES:`, after scheduling and
  allocation, so the load and its use are adjacent bytes and no call can be moved between them.
- `MInstr` — an opcode (`Mov, Add, Sub, Imul, Cmp, Test, Lea, Shl, …, Jcc, Jmp, Call,
  Ret, Push, Pop`) + operands + a per-opcode **def/use descriptor** (the same shape the
  scheduler already consumes), so liveness, allocation and scheduling all read one model.
- `MBlock` (label + `MInstr` list + successors), `MFunction` (blocks, virtual-reg count,
  stack-slot table, frame size), mirroring the SSA CFG.

## Instruction selection (Stage 2)

Per-block, walk `block.Instructions` and lower each SSA instruction to `MInstr`s over
fresh virtual registers (the SSA value → its defining vreg). Start with the integer
core that the differential batteries exercise: `IrConstantInt`, `IrBinary` int ops,
`IrCmp`+`IrCondBr` (compare→`Jcc`), `IrBr`, `IrLoad`/`IrStore`/`IrGep`/`IrAlloca`,
`IrCall`/`IrRet`, `IrCast` int width changes, `IrPhi` (lowered to parallel copies on
predecessor edges — out-of-SSA), plus the x87, runtime-call, string and intrinsic forms
documented below. A construct without an exact lowering still declines rather than guessing.

### Idioms — the two places a shape spans more than one instruction

One SSA instruction at a time is the right default and the wrong answer for a handful of shapes,
which split cleanly by *where the shape lives*.

**In the IR** — `InstructionSelector.Idioms.cs`. The optimizer reduces several BASIC constructs to
plain arithmetic, and this target has a shorter spelling for the result. `IfConversion` first turns
the explicit `IF x < 0 THEN x = -x` diamond into the same canonical form as the intrinsic. `ABS(x)`
arrives as
`(x XOR (x >>a 15)) - (x >>a 15)` and is `CWD / XOR AX,DX / SUB AX,DX`; `SGN(x)` arrives as
`(x > 0) - (x < 0)` and is `CWD / NEG AX / ADC DX,DX`. Both name `DX` and so cannot be written over
virtual registers at all — `CWD` *is* the sign mask, and there is no other instruction on this part
that produces one in a step. A float operation whose right operand is a literal or a widened integer
reads that operand out of memory (`FMUL qword [.fc…]`, `FIADD word [cell]`) instead of pushing it,
which also removes the conversion and the 80-bit temporary a widening would otherwise need.

And the min/max canonicalization, which is not a shortening but a *unification*: a `select` whose two
arms are its comparison's two operands is a minimum or a maximum, and BASIC has four spellings of each
(`IF a > b THEN m = a ELSE m = b`, `MAX%(a, b)`, the one-armed clamp, `MIN%`). Reversing the arms is
the same choice through the negated predicate, and a strict ordering may be relaxed to its or-equal
twin because the two differ only where the operands are equal — where both arms answer the same value.
Canonicalizing both brings the four to one shape, which is the shape the intrinsic and the direct
emitter already produce.

Each pattern is collected before the block walk, because a pattern is owned by its LAST instruction
and the ones in front of it must be recognised as absorbed when the loop reaches them — which is
earlier. Every absorbed instruction is single-use and pure by the test that put it there.

**In the machine IR** — `Peephole.cs`, run at the end of selection. These shapes span instructions
that came from *separate* IR instructions, so they only exist once selection is over: an ALU operand
read straight from memory rather than staged through a register (`ADD d,[n]`), a cell read-modified-
written in place (`INC [a]`, `ADD [a],imm`), a bit test that never materializes the masked value
(`TEST x,mask` for `MOV v,x / AND v,mask / CMP v,0`), and a copy chain that collapses to one copy
(`MOV v,src / MOV w,v` is `MOV w,src`, and a copy straight back to its own source is nothing at all),
and crossed scalar loads/stores folded to `XCHG reg,[cell]`. All five are guarded by a census of the whole
function — the value being removed is defined and read only by the instructions being rewritten — and
by a barrier scan for anything in between that writes memory, clobbers the register file or writes a
register the folded address is formed from.

The addressing rule is the one that costs coverage if it is got wrong. A value used as a memory base
or index may only live in `BX`/`SI`/`DI` and cannot itself move to memory
(`LinearScanAllocator.LegalFor`), so lengthening such a value's live range is exactly the move that
makes a function fail to allocate. A register-free cell — a frame slot, a parameter word, a module
variable — lengthens nothing and folds at any distance; a register-formed address folds only into the
instruction immediately following the load. The read-modify-write form has no such limit in the other
direction, because it deletes two of the three accesses and the address register's range *shrinks*.

"A copy straight back to its own source is nothing at all" holds only while the register is
**virtual**, and that qualification was missing. A virtual keeps its identity: the allocator gives it
an interval spanning every mention, so a value something still reads later still interferes. A
physical register has neither an id nor an interval — it is protected only over the window between
the instruction that fills it and the instruction that reads it out (`InFlightByIndex`), and deleting
both ends of the copy deletes the window. `PassW% = a \ 2` is the shape that showed it: an unsigned
16-bit divide widens and goes through `rt_ldiv`, which answers in `DX:AX`; the selector copies the
pair out and copies the low half back into `AX` for the `RET`, and folding those two away left `AX`
mentioned *nowhere* between the call and the return — so the allocator gave `AX` to the unused high
half and `MOV AX, DX` overwrote the answer on its way out. The function returned 0 for every input,
with the optimizer on and only with it on, since the pass is gated on it.

Two more read the function as a **layout** rather than as a set of values, and so run once at the end
rather than to a fixpoint with the others. `MachineEmitter` lays the blocks out in `MFunction.Blocks`
order, which makes each block's neighbour a fact: a `JMP` to the block laid out next is the
fallthrough and goes, and a `Jcc next / JMP away` pair is `J!cc away` — the same two successors on the
same two conditions, one instruction instead of two. Neither can be done during selection, where a
block does not yet know what follows it. A jump writes no register, so an ABI-pinned one (the switch
dispatch's guard, which carries the pinned sequence's clobbers) folds like any other and the inverted
branch keeps the list. The polarity a range test ends up with is therefore the layout's choice, not
the shape's: `cmp ax,9 / jbe in` and `cmp ax,9 / ja else` are one unsigned compare either way.

And last, `MOV r,0` is `XOR r,r` wherever the flags it dirties are provably dead — a byte shorter on a
word register, three on a dword one, and left alone on a byte register where both spellings are two.
The rewritten instruction names the register twice but declares no read of it, which is the truth and
is what keeps liveness from reaching back for a definition that does not exist. Naming it twice does
make `Spiller` decline the value, and that is right too: there is no memory-to-memory `XOR`.

Both stages are gated on `SelectionTarget.Optimize`: with the optimizer off, selection writes what it
would have written.

## Liveness + linear-scan allocation (Stages 3-4)

Compute live intervals over the machine function (backward dataflow; SSA + dominators
make this exact). Linear-scan assigns virtual registers to `{AX,BX,CX,DX,SI,DI}` (BP/SP
reserved for the frame), with eligible 386 dwords using the corresponding `E*` alias, and spills the
furthest-next-use interval to a stack slot on
pressure. This is where **register reassignment happens for real**: independent values
land in distinct physical registers, so `x=x*2+7 : y=y*3+15` keeps `x` and `y` apart.
Constraints handled here: `Imul`/`Mul`/`Div` implicit `AX`/`DX`, shift-count in `CL`,
call-clobbered registers across `Call`.

## Scheduling (Stage 6) + emission (Stage 5)

Run the dependency scheduler over virtual-register machine IR, preserving calls, physical-clobber
sequences, x87 stack order, flags and memory dependencies. Linear scan then allocates that final
order. Emit each `MInstr` through the existing `Assembler` methods; encoding, length and fixups are
already handled there, so wall 2 never arises. The byte-level scheduler stays as the ceiling for the
direct codegen path.

The scheduler also **weighs its own reordering against the register file**, and keeps the written order
when a proposed one would hold more values alive at once than six. Independence and register pressure
are the same quantity read two ways, so a list scheduler maximizing the first is maximizing the second
— see "Scheduling is not free on six registers" below.

## The routed path DECLINES; it never THROWS

This is the property everything else in this document rests on, and it is worth stating as a rule
rather than leaving implicit in each stage.

A construct the back end cannot compile must **decline**: `InstructionSelector.Decline`, a null from
`LinearScanAllocator.Allocate`, an `IrLoweringException` caught by `IrLowering.TryLowerModule`. A
decline is safe and it is *named* - routing is mandatory, so `CodeGenerator` reports it as a compile
error ("routing is mandatory and 'X' was not taken by the x86-16 back end: <reason>"), and
`BackendCoverageTests`' histogram records the reason, where it can be ranked and closed.
`MandatoryRoutingTests` also compiles every `tests/diff` program under its source dialect (root
programs use PB 3.5), with and without optimization. It rejects front-end errors, backend errors,
an unrouted main body, and an empty executable; parsing every program as PB 3.6 would not prove that
the original dialect reaches this path. The per-dialect statement battery covers all 19 dialects;
the differential corpus is a deeper but narrower set of executable programs.

A **throw** is none of those things. It ends the compilation with a stack trace, emits no executable,
produces no diagnostic, and is invisible to every census here, because the function neither routed nor
declined. An empty decline histogram says nothing about it. With no second code generator to fall
back on, a decline is a diagnostic the user can act on, and a throw is only a crash.

Three consequences follow, and each is enforced rather than hoped for:

* **The check belongs where declining is still possible.** By `MachineEmitter` the routing decision is
  made and there is no clean way left to refuse - which is why the inline-asm parse moved into
  `InstructionSelector.SelectInlineAsm` and why `CodeGenerator.DataGlobalsResolve` asks the resolver
  about every global a function names before that function may route, rather than discovering at
  emission that one has no cell.
* **An invariant violation is loud, and says it is one.** `BackendInvariantException` exists so that
  reading a stack trace tells "this program uses something we do not support" from "this back end has
  a bug". Every message names the function that found the violation and states the invariant that was
  broken, not only what was observed: *"operand 3 is not a source"* says where to look, *"the selector
  emits only Register/Immediate/Memory operands into a source position"* says what to look for.
* **The gate is `BackendNeverThrowsTests`, and half of it is generated.** Every corpus program is
  compiled routed, optimized and unoptimized, and any unhandled exception fails. That half alone is
  not enough: a corpus program is one somebody wrote to work, so its operands are the shapes the
  selector already handles - every corpus shift is either 32-bit (where `SelectWideShift` declines) or
  a literal count in 1..31, which is exactly why `SHIFT RIGHT a%, n%` reaching the assembler with no
  encoding survived both a green corpus and a green differential battery. The generated half therefore
  varies the axis the corpus holds constant: 30 construct bodies against 11 operand shapes - a runtime
  value the optimizer cannot fold, and the literal boundaries of the encodings the selector picks
  between - which is 990 routed compilations. Both halves carry a can-this-measure-anything test,
  because a program that routes nothing compiles the same image twice and agrees by construction.

## Gating + verification

The backend was first gated as an **optimiser** feature, behind an explicit opt-in, with
everything it could not take falling back to the direct codegen. That gating is gone: the
backend compiles every procedure and module body of every program, optimized or not, in
every dialect, units included; the optimiser flags only decide which passes run in front of
it (unoptimized, the middle end runs only `IrMiddleEndPipeline.Legalize`). It is verified by
the **differential oracle** — output equivalence to the genuine compilers across all
batteries (`scripts/run-diff-tests.sh`, last measured 592 / 0 / 0 on dosbox-staging); the
backend changes the emitted bytes, so it is verified by *output*, not byte-identity.

## Status

All six stages are implemented and unit-tested (the pipeline runs end to end:
`SSA IR → InstructionSelector → MachineScheduler → LivenessAnalysis →
LinearScanAllocator → MachineEmitter → Assembler → machine code`):

- **Stage 1 — MachineIR** (`Backend/MachineIr.cs`). ✅
- **Stage 2 — instruction selection and target-gated machine transforms**
  (`Backend/InstructionSelector.cs`, `Backend/MachineLoopRotation.cs`), the corpus-covered integer,
  x87 and runtime-call forms; declines unsupported shapes. ✅
- **Stage 3 — liveness / live intervals** (`Backend/LivenessAnalysis.cs`). ✅
- **Stage 4 — linear-scan allocation** (`Backend/LinearScanAllocator.cs`), with BX/SI/DI address
  constraints, memory spilling, rematerialization and live-range splitting — *this is the register
  reassignment*. ✅
- **Stage 5 — emission** (`Backend/MachineEmitter.cs`), virtual→physical rewrite + frame-slot resolution through the `Assembler`. ✅
- **Stage 6 — machine scheduling** (`Backend/MachineScheduler.cs`), pre-allocation interleaving with
  physical-clobber barriers. ✅

The backend is the only production code generator: it owns every procedure and the module body,
and a function that does not lower, select, schedule and allocate is a compile error. The direct
emitter it replaced, and the switch that chose between them, are gone
([DIRECT-EMITTER-RETIREMENT.md](DIRECT-EMITTER-RETIREMENT.md)). The sections below retain the
implementation findings in the order they were discovered; they were written while the direct
emitter still existed, so its comparisons, its fallback and the `UseExperimentalBackend` /
`PBC_X_BACKEND` switch they mention describe that period.

### Activation finding (empirical — a routing was prototyped, harness-tested, and reverted)

A statement-level routing was prototyped: eligible INTEGER `+`/`-`/`*` assignments compiled by the
backend, reading and writing the variables' **existing memory cells** (frame-reuse, so the calling
convention and result return stay with the unchanged codegen). It produced **correct output in
isolation** — `c% = a%*2 + b%*3 + a%*5` ran in DOSBox and matched the oracle — but running the whole
battery with it forced on showed it is **unsafe to activate this way**: in optimized code a variable's
current value is frequently **not in its memory cell**, so the backend's cell reads go stale. Two
distinct causes were confirmed by minimal repros:

1. **Register residency (O5).** A loop counter/accumulator kept in `SI`/`DI` (`s% = s% + i%` inside a
   `FOR`) — the memory cell is stale. Excluding `ResidentRegOf(symbol) != null` fixed those two batteries.
2. **Constant propagation + dead-store elimination.** `x% = 7` is propagated into later uses and its
   store elided, so `x%`'s cell stays `0`; the backend read `0` and computed `y%*320 + 0` instead of
   `+ 7`. No cheap local test exists for this — it needs the optimizer's propagation/DSE state.

**Conclusion:** memory-cell sharing cannot safely activate the backend inside the optimized pipeline.
Safe activation needs either (a) **frame ownership of a whole region/function** so the backend holds
values in its own registers and never reads a stale cell — but eligible small functions are
*inlined/const-folded away* before emission, so this needs the backend to handle the post-inlining
shapes (control flow, calls, larger bodies); or (b) a real integration with the optimizer's
residency/propagation/liveness state. Both are substantial. The prototype routing was **reverted**
(unsafe to ship even gated); the verified machinery above is retained as the foundation.

### Activation finding #2 — PB integer arithmetic is FLOAT in the IR (the frame-ownership blocker)

The frame-ownership path (compile a whole pure-INTEGER function via its SSA IR — no shared cells, so
no staleness) was then prototyped: `TryLowerModule` → IR passes → `TrySelect` → `Allocate` →
`EmitFunction`, with the function excluded from inlining and the register-parameter convention so its
stack ABI matches the call sites. It wired in cleanly (gated, default off) and the build/tests stay
green — but **0 functions route**, because `TrySelect` declines them. The reason is fundamental:
`IrLowering` lowers PowerBASIC's integral `+`/`-`/`*` to **floating point** (PB's display semantics —
`PRINT A%*B%` shows `9E+8`). So `FUNCTION F%(a%,b%) : F% = a%*2 + b%*3` lowers to:

```
%0 = sitofp i16 %a to float ; %1 = fmul float %0, 2.0
%2 = sitofp i16 %b to float ; %3 = fmul float %2, 3.0
%4 = fadd float %1, %3       ; %5 = fptosi float %4 to i16 ; ret i16 %5
```

The selector handles integers, not `sitofp`/`fmul`/`fadd`/`fptosi`, so it declines. A "pure integer
function" therefore has **no integer IR**. So activation needs one of: **(a)** float/x87 instruction
selection (handle the FP ops + conversions — substantial), or **(b)** an **integer-recovery IR pass**
that rewrites `fptosi(fadd(fmul(sitofp x, C1), fmul(sitofp y, C2)))` back to integer
`add(mul(x, C1), mul(y, C2))` whenever the result is stored as an integer — sound for `+`/`-`/`*`
because the wrapped (mod 2¹⁶) result is identical, and it would let the existing integer selector fire.
Option (b) is the more tractable next step. The prototype routing (gated, non-firing) was reverted at
the time; the verified machinery was retained.

### Activation — DONE (option b: the integer-recovery pass + frame-ownership routing)

`Ir/Passes/IntegerRecovery.cs` implements option (b): it rewrites `fptosi(float-tree)` back to integer
`add`/`sub`/`mul` over the original `iN` values (sound — the stored result is mod-2ᴺ either way, exactly
what the direct codegen already does). With it in the back end's IR pipeline, eligible integer
functions get genuine integer IR and the selector fires. The routing (`CodeGenerator.Backend.cs`):

- `BackendProcs` — `TryLowerModule` → standard IR passes → `IntegerRecovery` → standard passes →
  per-eligible-function `TrySelect` + `MachineScheduler.Schedule` + `LinearScanAllocator.Allocate`.
- Eligible = a procedure declared with the **default (BASIC/PASCAL) calling convention**, supported
  scalar BYVAL parameters/results, no procedure-local error handling, and IR that fully selects +
  allocates. Unsupported constructs decline automatically. The back end owns the
  **whole function via SSA** — no shared memory cells, so it never reads an optimizer-stale cell (the
  blocker the cell-sharing prototype hit).
- The function is excluded from inlining (`CodeGenerator.cs:601` `isInlinable` predicate) and from the
  register-parameter convention (an `OptRegParm.Apply` skip predicate), so its emitted stack ABI matches
  the call sites; `EmitBackendFunction` emits the standard prologue / argument loads / body / `RET n`.
- Selection fixes for real IR: a register is materialized for an immediate `IMUL` multiplier (`a%*2`);
  argument vregs are numbered before phi vregs so argument `i` is vreg `i`.

### Definition ABI and call-site ABIs (`CallingConventionTests`, `BackendRegisterConventionRoutingTests`)

`MachineEmitter.EmitFunction` began with exactly one calling convention: arguments pushed left to
right at `[BP+4..]`, callee-cleans through `RET n`, nothing in a register. That is PowerBASIC's
default (`BASIC`, and `PASCAL`, which is identical in every respect the frame cares about). Procedure
**definitions** using another convention therefore declined, and the former selector also assumed
that same convention at every ordinary call site, which miscompiled foreign stack calls:

| declared | what routing produced BEFORE the ABI work below |
|---|---|
| `WATCALL` / `FASTCALL` | `LayoutFrame` puts the leading parameters at NEGATIVE offsets, filled only by the direct prologue's `AX,DX,BX(,CX)` spill. The routed prologue has no spill, so the body reads its arguments out of an unwritten frame — the recursive probe printed ` 0` for a call that answers ` 13` |
| `CDECL` / `STDCALL` definition | the routed frame would still lay parameters out for left-to-right arguments rather than the declared right-to-left order |
| `CDECL` definition | the routed epilogue would still emit callee cleanup instead of an ordinary `RET` |

All three rows are closed: every near convention routes as a definition as well as a call site.
`EmitFunction` takes the incoming `AX,DX,BX(,CX)` as an explicit prologue spill for a register
convention, and starts its own stack slots below that reservation, so an `alloca` is never handed
parameter 0's address; `X86CallAbi.TryDefinitionStackLayout` supplies the `[BP+offset]` order and the
cleanup for the stack ones. `IsBackendAbiConvention` therefore no longer gates routing - it answers the
narrower question its name reads as, which is whether this is the one frame shape BOTH emitters lay out
identically. `DirectCalleeWithCompatibleAbi` and the semantic merger's call-target filter are what ask
it, because each crosses the routed/direct boundary and cannot cross a frame the two paths describe
differently. It is written in terms of the two predicates the direct emitter already uses
(`PushesRightToLeft`, `CallerCleansStack`) plus `IsRegisterConvention`, so a convention added later is
excluded until someone states its stack discipline.

Calls are now distinct from definitions. `IrCall.Convention` carries BASIC, PASCAL, CDECL, STDCALL,
FASTCALL, MSFASTCALL, BCFASTCALL or WATCALL identity (and O0282's private `WatcallFpc`) through
cloning and optimization. `X86CallAbi` maps that identity to near
or far return-address width, stack order, cleanup ownership and argument registers. `SelectCall`
consumes all six near descriptors. CDECL and STDCALL reverse argument **groups** while preserving each
multiword value's high-to-low word order, and CDECL emits `ADD SP,n` immediately after the call.
FASTCALL stages up to three leading words in AX/DX/BX, pushes overflow left to right and leaves cleanup
to the callee. WATCALL allocates words from AX/DX/BX/CX and LONGs to DX:AX or CX:BX; failure to find a
legal pair ends register allocation, overflow is pushed right to left, and the caller restores SP.
The call names the physical inputs in machine IR, and each staging move reserves the prefix it has
filled, so scheduling, spilling and allocation cannot silently overwrite an earlier argument.

MSFASTCALL and BCFASTCALL allocate each argument by class - ints AX, DX, BX; near pointers BX, AX,
DX; a LONG only DX:AX - push the rest left to right and leave cleanup to the callee; unlike Watcom, a
later argument may still take a register after an earlier one was pushed, so the stack arguments are
`X86RegisterArgumentLayout.StackArguments`, not a suffix. All register conventions share
`X86CallAbi.PlanRegisterArguments`; `HasUnsupportedRegisterParam` asks it of a source declaration and
rejects a class with no modelled rule (an aggregate, a Microsoft far pointer) and the repository
FASTCALL's multiword values. Definitions reach that check through `LayoutFrame`; external
declarations have no frame, so `EmitCall` applies the same rule before either caller path can bypass it.

### The routed frame

A procedure with a **local array** used to be kept off the back end outright, after `CODEGEN.BAS`
printed `accumulate-32283` where the direct emitter prints `accumulate 3`. That was blamed on the
frame layout — the routed function getting its slots from `MachineEmitter` while the direct path lays
locals out through `LayoutFrame` — and it was the wrong diagnosis. Two smaller, more specific defects
were, and both show *only* on an array, because a scalar is one slot and is written before it is read:

1. **A multi-slot alloca pointed at the top of its block.** Stack slots are laid out *downward* from
   `BP` (slot 0 at `[BP-2]`, slot 1 at `[BP-4]`, …) while a GEP walks *upward* from its base, so
   pointing at slot 0 put element 0 at the block's high end and sent every later element climbing over
   the saved `BP`, the return address and the caller's arguments. The base is the block's **last**
   slot. A `DIM a%(0 TO 49)` that summed its fifty elements was reading the parameter list back and
   reporting plausible numbers for it.
2. **The prologue never zeroed the frame.** PB gives every local a zero start; the direct path spells
   this `REP STOSW` over the whole frame and the routed one now does the same, before the argument
   loads (it clobbers `AX`, `CX`, `DI` and `ES`, and at that point no allocated register holds
   anything). Spill slots get zeroed along with the allocas — they are written before they are read,
   so it costs only the instruction.

With both fixed the exclusion is gone, and the corpus differential agrees on every routed program in
both optimization modes.

### String ownership - who is allowed to free a handle

`DosRuntime.Strings.cs` states the rule its routines are written to: **every string value in generated
code is an owned temporary**, and a routine documented as "consumes" frees what it is handed.
`rt_strcat` consumes both operands; `rt_str_print` consumes what it prints.

Reading a string *variable* is therefore the case that needs care, because the handle in the cell
belongs to the cell. The lowering used to hand it straight on, and nothing noticed while no
string-printing function was routed. The moment `rt_print_strvar` got an ABI entry, `PRINT a$` twice
printed `hello` and then nothing, and `a$ + b$` emptied both operands - a use-after-free that does not
fault, because freeing a handle only marks its descriptor free and the next read finds a zero-length
string and prints it happily. `IrLowering.BorrowString` now copies (`rt_strdup`) on every read of a
string variable or array element, which is what the direct emitter does and what makes the consuming
entries safe to list at all.

### Coverage, measured (`BackendCoverageTests`)

Widening the selector is only worth doing in the order the corpus demands, so the census runs the
back end's own pipeline over all 162 battery programs and prints a histogram of **why** each
function declines. That measurement immediately paid for itself twice:

- **a crash, not a decline.** `PointerMemory`/`Operand` looked a value up in the vreg map with the
  indexer, so a function loading a module-level global threw `KeyNotFoundException` *out of the
  compiler*. Every operand now goes through a guarded `TryOperand`, which declines - the whole
  point of the back end being an opt-in path is that it falls back, never fails.
- **a pointer is a word.** `RegSize` mapped `ptr` (which carries no bit width - it is a target
  property) to a *byte*, disagreeing with `SizeOf`'s 2 bytes, so a pointer-typed load would have
  been sized wrongly.

The ranking it produced was unambiguous: **`IrCall` was 87 % of all declines** (52 of 60), and of
those, 47 were calls to `rt_*` runtime declarations from the un-routed `main` body while 5 were
calls to defined procedures from exactly the functions the routing does take.

### Calls (the widening that ranking bought)

`SelectCall` handles both a direct call to a defined procedure/linker-resolved declaration and a computed
**near** IR code pointer. It reads the convention recorded on `IrCall`: BASIC/PASCAL push argument groups
**left to right** and let the callee clean, CDECL/STDCALL push them **right to left**, and CDECL restores SP
in the caller. Integer results arrive in `AX` or `DX:AX`; IEEE results arrive in `ST(0)`.

For a computed target the selector stages the 16-bit pointer in `BX` immediately before the transfer and
emits `CALL BX`. That is the 8086 `FF /2` `CALL r/m16` form, not the PB36 delegate ABI: source-level
`ProcPtrType` values are eight-byte fat closures with a far code pointer plus environment and continue to
use their dedicated legacy far-call lowering. First-class direct function addresses inside IR are represented
as `MOperand.CodeOffset`; when one is passed as a word argument it is materialized through `MOV reg, OFFSET`
then `PUSH reg`, avoiding the 80186-only `PUSH imm16` encoding on baseline 8086 targets.

Two soundness rules make that safe:

- **The call clobbers the whole register file.** This ABI preserves nothing: a callee owns `AX`-`DX`
  as scratch and may use `SI`/`DI` for loop residency without saving them. The `MInstr` declares all
  six, so the allocator refuses to keep any value in a register across the call and — having no
  spilling yet — declines the function instead of letting a value be destroyed.
- **A SPEED-optimized routed function may only call routed functions.** The two sides must agree on the
  ABI, and `OptRegParm` may convert a directly-emitted procedure to the register convention after this
  set is known. That conversion does not run when optimization is off or has a non-SPEED objective, so
  a routed caller may then call one unambiguous, locally defined BASIC/PASCAL procedure through the
  shared stack convention. An unresolved declaration is still refused. Routing iterates to a fixpoint
  in every mode.

The mixed unoptimized case exposed one more state boundary. A routed `main` bypasses the direct
emitter's statement walk, but direct procedures are emitted afterwards and read the final lexical
`$ERROR` state that walk normally leaves behind. The routed branch now replays those metastatements;
without it a direct recursive callee lost `$ERROR STACK ON`, overwrote memory, and jumped into data
instead of raising Error 201 into main's routed handler.

A `CALL` also needs the callee's real `Label`: procedure labels are minted with `DefineLabel`, a
different registry from `Assembler.Lbl`, so looking the name up there would create a fresh,
never-bound label and the image would not assemble. `MachineEmitter` takes a resolver from the code
generator (`CalleeLabel`) and throws if the routing ever admits a call it cannot bind.

Self- and mutual recursion route as a result (`Down%(n%-1)` selects); the remaining defined-procedure
declines are now precise and each names its own next increment — a `BYREF` parameter arrives as a
`ptr` the eligibility gate does not admit.

### 32-bit values are register pairs — and were silently truncated before

x86-16 has no 32-bit register, so a `LONG`/`DWORD` lives in a **pair**. The selector mints two
ordinary virtual registers per value (low in `_vregs`, high in `_hiVregs`), which keeps the allocator
free of any pairing concept: it places and spills the halves like anything else, and only the
ABI-pinned spots name physical registers — a `LONG` result goes back in `DX:AX`, as the direct
codegen's convention says (*"Results: AX / DX:AX / ST0 / string handle in AX"*).

What the pair lowering replaced was a **latent miscompile**. A 32-bit load used to mint a single
`Dword`-sized virtual register and emit one `MOV` — and because the emitter resolves every memory
operand as `Mem.Word` and every register by identity regardless of size, that read the **low 16 bits
only** and carried them as the whole value. Such functions selected. They now either lower correctly
or decline honestly, which is why the measured coverage moved *down* from 15 to 13: a coverage number
is only worth defending when every function under it is actually right.

Selected today: `add`/`sub` with the carry threaded through `ADC`/`SBB`, the bitwise ops half by half,
`sext`/`zext` from a word (the sign smeared with `SAR 15`, or the high word cleared), `trunc` to a
word (free — the low half is already its own register), loads and stores as two word accesses at
`+0`/`+2`, and the `DX:AX` return. Declined: multiply, divide and the shifts, which need a runtime
helper; and a 32-bit **parameter**, because the prologue loads one word per argument into
`allocation[i]` and a pair breaks that correspondence.

The `ADC` must not be separated from the `ADD` whose carry it reads. It is safe by the scheduler's
own model rather than by luck: flags are ordered RAW, WAR *and* WAW, so every flag-touching
instruction is totally ordered and none can be placed between the two halves — while a `MOV`, which
touches no flags, may freely move through.

### Truth values, and why selection splits blocks

BASIC's comparison result is `-1`/`0`, not `1`/`0`, and the 8086 has no `SETcc`. So a comparison
whose **result is used** — assigned, combined, passed — rather than folded into a branch is
materialized by branching around it, and the `select` that the IR's if-conversion pass leaves behind
goes back to a branch for the same reason (no `CMOV` before the Pentium Pro):

```
    CMP  lhs, rhs            CMP  cond, 0
    MOV  dest, -1            MOV  dest, ifTrue
    Jcc  done                Jne  done
    MOV  dest, 0             MOV  dest, ifFalse
done:                     done:
```

`MOV` does not disturb flags, which is what lets it sit between the compare and the branch.

Structurally this is the larger change: selection can no longer assume **one machine block per IR
block**. Appends go through a block cursor, and the out-of-SSA phi copies for an IR block must be
inserted in whichever machine block control finally *leaves* from — not the one it entered. Getting
that wrong would put a loop-carried copy on an unreachable path, so it has its own regression test.

**An edge's phi copies are a parallel copy, and writing them out is a scheduling problem.** Every phi
on one edge reads the values the predecessor *ends* with, so a sequence of `MOV`s is only faithful in
an order where no copy overwrites a register a later one still has to read.
`InstructionSelector.SequenceEdgeCopies` finds one: a copy is ready once no copy still waiting reads
its destination. That orders every acyclic edge — which used to decline anyway, because the old test
asked whether a source was *any* destination, and `a <- b` beside `b <- c` satisfies that while needing
nothing but the other order.

What no order can answer is a **cycle**, of which the two-value swap is the smallest; it is what a
loop-carried exchange writes, and `DIFF39` and `DIFF49` write it with the optimizer off. One value has
to be held outside the cycle while the rest move over it, so the cycle is broken by copying one
destination's incoming value into a fresh virtual register *first* and rewriting every remaining reader
of it. That saving copy is emitted before anything overwrites the register it reads, which is what
makes it a save rather than a second reader, and a cycle cannot re-form because the scratch is never
itself a destination — so at most one scratch per cycle is minted.

A scratch rather than `XCHG`: these are virtual registers, so an exchange would have to be undone in
the allocator's terms rather than the selector's, and a value the spiller has put in the frame has no
exchange instruction at all. Because it is minted at *selection*, it is an ordinary value the allocator
sees from the start — not a spiller-minted one, and so deliberately not a member of
`MFunction.MovedValues`, whose meaning is "already moved once during spilling" and which the spill
loop's termination measure reads (see "the spill loop terminates because a measure falls"). Adding a
value before the loop starts raises the measure's starting point; it cannot stop it falling.

A later `sext` of such a comparison costs nothing: the value is already a full word of `-1`/`0`,
which is exactly what the widening would have produced.

**Verified.** Gated behind `UseExperimentalBackend` (`PBC_X_BACKEND` / `--x-backend`), default off (a new
path alongside the battle-tested direct codegen). With it **forced on, all 241 differential batteries
are byte-identical to the genuine compilers** — every eligible integer function across the corpus is
compiled by the back end (register-allocated and scheduled), output-identical to the oracle — and the
2135 unit tests pass with it off (no-op). So register reassignment + instruction scheduling now reach
real programs through the in-house back end, end to end, oracle-verified. At that stage, widening
eligibility (float/x87 results, string/array params, the main body) was future work; the
integer-function path was live and verified.

### The data-layout bridge: globals, shared arrays, and STATIC locals

The back end lays out no data of its own — the whole-program codegen does — so a scalar global access
becomes a named `MOperand.DataCell` that resolves at emission to exactly the `Mem` the direct emitter
uses for that symbol (`TryDirectCell`). A shared-array GEP starts from `MOperand.DataOffset(g.name)` and
adds its constant or runtime byte offset. Both paths therefore address the same storage.

The question that had to be settled first was whether that cell can be **stale**, since the
cell-sharing prototype was reverted for exactly that reason. It cannot, for two independent reasons,
and both are properties of the existing code rather than assumptions:

- a global a *procedure* can see is `SHARED`, and `SsaForm.IsTrackableShape` excludes `IsShared`
  variables from SSA tracking — so no store to one is ever elided by dead-store elimination and no
  read of one is ever folded to a constant;
- register residency, which could otherwise hold the value in `SI`/`DI` while the cell went stale,
  requires an `SI`/`DI`-clean region — and a call is not clean, so a loop containing a call to the
  routed function cannot keep the global in a register.

A `STATIC` local also borrows its direct-emitter cell. Its IR name is
`static.<procedure>[.<overload-index>].<local>`, so same-named locals in different procedures cannot
alias and the emission bridge can recover the exact `VariableSymbol`. A synthesized IR global such as
`.data_cursor` still has no source symbol to borrow; it declines, and the emitter throws rather than
guessing if routing ever admits one it cannot address.

### Integer switches on a 16-bit target

`IrSwitch` is selected without relying on an 80186 instruction or a target-owned jump-table format.
An 8/16-bit selector becomes repeated `CMP`/`JE` pairs followed by a jump to the default. A 32-bit
selector is grouped by high word: the dispatch block chooses a high-word group, and that block compares
the low-word cases. Equality therefore covers all 32 bits using ordinary 8086 word operations.

The IR defines switch equality by fixed-width bits, so signed and unsigned spellings of the same case
pattern match throughout SimplifyCFG, SCCP, and selection (`i16 -1` equals `i16 65535`). Verification
rejects non-integer conditions, out-of-width cases, and duplicate bit patterns before those stages run.

The introduced machine-only group blocks carry exact successor metadata. Phi copies for every IR edge
remain in the original dispatch block before its first conditional jump, so later scheduling and
liveness see the values on every path. Language-level `ON GOTO` first coerces its selector to the
historical 16-bit `INTEGER`, so `65537&` selects arm 1 exactly as it does in the direct emitter. Focused
execution covers negative, zero, all in-range arms, the above-range default, and that LONG truncation;
target phis and general raw-I32 switches are separately selected, scheduled, and allocated. This
removes the last named-procedure decline in the current corpus: selection/routing moves **224 → 225 of
240** with allocation declines still at zero.

### A dispatch is not a compare chain — and it is not a pass either

The compare chain above is correct for every switch and right for almost none of them. What pb36
promises a `SELECT CASE` is O(1) dispatch, and the direct emitter delivers it five different ways
(O0029/O0032/O0098/O0099/O0100/O0101). A routed function got none of them, and the reason was in two
places at once.

**The IR had no switch to select.** `IrLowering` renders `SELECT CASE` exactly as the source reads:
one block per arm, each with its own `icmp`/`or` tree and its own `condbr`. By the time selection sees
it there is no statement left — twelve compares in six blocks — and no amount of machine-level
cleverness recovers a dispatch from that. `Ir/Passes/SwitchFormation.cs` puts it back: a branch
condition is read as the SET of subject values that make it true, over closed intervals, so `x = k`,
`x <> k`, `x >= lo AND x <= hi`, `OR` and `AND` all reduce to one algebra; the chain is then walked
through its false edges and every arm's set folded into a single `IrSwitch`. Three source spellings
collapse into the same object — a value list, a range (whose two signed compares intersect to one
interval), and the `IF k = 1 OR …` / `IF k <> 2 AND …` De Morgan pair.

**The selector had no objective and no operand for a table.** Both were prerequisites rather than
details:

- `MOperand.BlockAddressTable` is a table of block addresses assembled as DATA into the code stream,
  immediately behind the `MOpcode.JmpIndexed` that reads it — the only place a near `JMP word [BX+t]`
  can reach it. It has three forms: plain (one word per index), byte-indexed (one byte naming a slot,
  the `$OPTIMIZE SIZE` compression) and key-verified (the perfect hash, where the index is
  `subject AND (2^k − 1)` and the value keyed at the slot is checked before the jump is taken).
  The whole idiom is ONE instruction because it is indivisible in a way the def/use model cannot
  express: the base register is fixed at `BX` (16-bit addressing has no other), and anything scheduled
  between the scaling and the jump would be scheduled into a table.
- `SelectionTarget` carries `$CPU 80386` and the `$OPTIMIZE` objective into the selector, replacing the
  bare generation boolean. It is what lets a wide membership window decline without a 386, and the
  byte-index table appear only under SIZE.

`InstructionSelector.Dispatch.cs` then tries the shapes cheapest-answer-first — a contiguous run to one
arm is an unsigned range test, a scattered set to one arm is a mask, several arms over a small span are
a table, a wide separable set is a hash, and eight or more remaining word cases form a balanced signed
decision tree — then falls through to the compare chain for a few cases.

Every shape holds the subject in `AX` and works in `AX`/`BX`/`CX`, as the direct emitter's do, so that
a resident `SI`/`DI` FOR counter survives. Fixed registers inside an allocated function have to be said
twice: the instructions carry `Clobbers`, which denies those registers to any value live across the
dispatch AND makes each instruction a scheduling barrier, so nothing independent can be moved into a
sequence whose registers are already spoken for.

One bug is worth recording because nothing about it looked like a dispatch. The chain walk marked a
block consumed when it STEPPED INTO it rather than when it folded its test in, and a `CASE IS > 1000`
arm evaluates perfectly well as a set of 31767 values before being rejected for being too wide — so the
walk ended on a block it had already counted as deleted, which was the block the switch had just made
its default. Every member reached its arm and every non-member fell into whatever followed. Only the
default path was wrong, which is why three quarters of the fixture still passed.

Dense 32-bit subjects use the same table after subtracting the LONG minimum through `DX:AX`: a nonzero
high word rejects the index before the low-word span check. Sparse LONG subjects deliberately retain
the high/low compare chain; the balanced tree compares signed words and cannot discard the high half.

### Binary-record strings and DX:AX runtime results

The `MKI$`, `MKL$`, `MKDWD$`, `MKS$`, and `MKD$` runtime declarations and their
`MKBYT$`/`MKWRD$`/`MKE$` aliases now map to separately trimmable wrappers. Integer values are staged
little-endian in `rt_scratch`; IEEE `SINGLE` and `DOUBLE` values are staged with declared-width x87
stores. Each wrapper then allocates and returns an owned BASIC string through the existing
string-memory kernel. Their inverse `CVI`, `CVL`, `CVDWD`, `CVS`, and `CVD` calls, plus
`CVBYT`/`CVWRD`/`CVE`, share the runtime's padding/copy kernel and load the exact scratch bytes at the
declared integer or IEEE width. Both one-argument and start-offset CV forms use this path.

Runtime calls returning a dword in `DX:AX` now copy both physical words to a fresh virtual-register
pair immediately after the call. The same explicit result convention covers integer-range `RND`,
`LOF`, and `LOC`; scheduler dependencies and allocation therefore preserve both halves instead of
silently treating the answer as a word.

This routes `DIFF08` and `DIFF58` end to end. At that milestone the census was **142/164 programs lowered**,
**227/240 functions selected and routed**, and **129/142 lowered module bodies owned**, with zero
allocation declines. The differential is **260 participating, 251 agreeing, 9 emulator-limited, and
0 disagreeing**; `DIFF08`'s two executions reach the executor's unimplemented DOS device-information
call, while `DIFF58` agrees in both modes.

### Segmented raw-memory comparison

Whole-value `TYPE`/`UNION` equality lowers to `rt_mem_compare(ptr, ptr, i32)`. On a segmented target,
an opaque near offset is insufficient: a module object lives in DS while a procedure-local object
lives in SS. The runtime ABI therefore derives each pointer's segment from its IR base and passes
`DX:SI` for the left address, `BX:DI` for the right, and the byte count in CX.

The separately trimmable `rt_memcmp` kernel installs those segments in DS/ES, compares unsigned bytes
with `REPE CMPSB`, restores both segment registers, and returns -1/0/1 in AX. Selection sign-extends
that word into the IR declaration's i32 result. Tests cover both DS globals and SS frame objects, plus
optimized and unoptimized execution against the direct emitter.

`DIFF10` now routes and agrees in both modes. The current census is **142/164 programs lowered**,
**228/240 functions selected and routed**, and **130/142 lowered module bodies owned**, with zero
allocation declines. The differential is **262 participating, 253 agreeing, 9 emulator-limited, and
0 disagreeing**.

### Segmented raw-memory copy and fill

Whole-record assignment and static-array `ERASE` lower to LLVM's `memcpy` and `memset` intrinsics.
The x86-16 ABI preserves their segmented addresses: each pointer carries a near offset plus a segment
derived from its IR base, using DS for module/static storage and SS for frame storage. The copy kernel
takes the source in `DX:SI`, the destination in `BX:DI`, and the exact byte count in CX; the fill
kernel takes `BX:DI`, the fill byte in AL, and the exact byte count in CX. The intrinsic volatility
operand must remain a constant i1 marker and has no runtime register slot.

The separately trimmable `rt_memcpy` and `rt_memset` entries install the destination segment in ES,
use byte-string operations on the baseline target without copy widening, and restore every segment register they change.
Optimized copies use `REP MOVSW` or `REP MOVSD` according to the CPU target; optimized 386+ targets also widen
zero fills to DWORDs, while nonzero fills remain bytewise. Both write the exact byte tail, so odd-sized record
tails are never rounded away. Focused tests compare optimized and unoptimized
images with the direct emitter for a seven-byte record copy and a static-array zero fill.

`DIFF23` and `DIFF74` now route as whole module bodies. Selection/routing moves **228 → 230 of 240**,
ownership moves **130 → 132 of 142**, and allocation declines remain zero. The differential moves to
**266 participating, 256 agreeing, 10 emulator-limited, and 0 disagreeing**; one of the four newly
participating executions reaches an existing direct-emitter test-CPU opcode limitation.

### Signed division: physical pins and the long-runtime bridge

`IDIV` is the first selected instruction that is **fixed to physical registers**: it divides `DX:AX`
and answers with the quotient in `AX` and the remainder in `DX`. Everything else in the machine IR
names its registers in its operands, so this is where two mechanisms have to carry the pin.

- **Allocation.** The `MOV AX,<dividend>`, `CWD` and `IDIV` all declare `Clobbers = [AX, DX]`, which
  is what keeps a live value (or the dividend itself) out of the pair. The result-reading
  `MOV <dest>, AX|DX` deliberately declares none, so the quotient may be allocated to `AX` again and
  the copy costs nothing.
- **Scheduling.** `MachineScheduler` used to build its dependency keys from the operands alone, so a
  clobberer and the `MOV` that reads its result out of `AX` had *no edge between them* and the list
  scheduler was free to hoist the read above the divide. A clobber now counts as a write, which also
  closes the same latent hole for `CALL`. Explicit physical clobbers are also scheduling barriers:
  before allocation, virtual work moved into a pinned sequence could later receive the pinned
  register and overwrite its argument or result.

The inline 16-bit form accepts a runtime divisor because the lowering has already emitted the Error 11
zero guard; a known nonzero constant lets the optimizer erase that guard. A literal `-1` still declines
because `MININT \ -1` overflows the hardware `IDIV`.

An adjacent signed quotient and remainder over the same SSA operands share that one `IDIV`: the first
operation captures both `AX` and `DX`, even when the lowering's duplicate zero-divisor guards put the
second operation in a dominated block. Functions with `ON ERROR` or inline assembly keep both divides,
because hidden control flow can resume between the two source operations.

Signed 32-bit `SDiv`/`SRem` instead use the runtime convention the direct emitter already relies on:
dividend in `DX:AX`, divisor in `CX:BX`, result in `DX:AX`, through `rt_ldiv`/`rt_lmod`. The shared
pair-call selector pins all four argument registers, declares the caller-saved clobbers, and copies
both result words back into virtual registers. Runtime divisors are safe here because the helper owns
the language path: zero calls `rt_raise` with Error 11, signed division truncates toward zero, the
remainder takes the dividend's sign, and `MINLONG \ -1` retains the established wrapped result.

### A RET reads the registers the result leaves in

The same missing half again, at the other end of the function. `InFlightByIndex` protects a physical
register over the window between the instruction that fills it and the instruction that names it as a
read — and a `RET` named none, so the `MOV AX, v` that places a result was the last mention of `AX` in
the block and the allocator was free to hand `AX` to a value defined after it. It did, on the very next
instruction:

```basic
FUNCTION Bumped&(BYVAL a&) NOINLINE
  Bumped& = a& + 1
  PRINT "out";            ' the result has to survive a call, so it spills
END FUNCTION
```

The two reloads came back as `MOV AX,[lo] / MOV AX,AX / MOV AX,[hi] / MOV DX,AX` — the high word
overwriting the low one on the way out — and the function answered 0 for every input, in both optimizer
modes. The INTEGER twin was always right, which is the tell rather than a coincidence: one register
means no second reload to be given the first one's.

`SelectRet` now builds the `RET` with its result registers as operands it READS
(`InstructionSelector.ReturningIn`). The emitter never looks at a `RET`'s operands — it special-cases
the opcode and writes the epilogue — so they exist purely for the analyses, which is where the gap was.
A float result rides the x87 stack and a `SUB` returns nothing, so both keep the bare form.

### A memory access that says it touches no memory

The scheduler has exactly one aliasing rule — order any pair where at least one side writes memory —
and it reads that rule out of each instruction's `MInstrEffect`. The rule is therefore only as good
as the descriptors, and one class of them was silent. `MOperand.DataCell`, `MOperand.StackSlot` and
`MOperand.ParamCell` are memory accesses that **name** their address instead of holding it in a
register; a dozen effect builders in `InstructionSelector` tested `operand is MOperand.Memory`, which
is the register-addressed form alone. `MOperand.IsMemoryAccess()` is now the one place the question
is answered (`Peephole` and `Spiller` already had private copies of the correct predicate — they call
the shared one).

What it cost, and why nothing had seen it. The 16-bit load path hard-codes `ReadsMemory: true` and
never asks; the 32-bit one goes through `MovEffect`, which did. So a LONG global loaded, added to and
stored back had its *reload* hoisted above the store to the very same cell:

```basic
SUB Bump() NOINLINE
  STATIC acc AS LONG
  acc = acc + 10
  PRINT acc;              ' routed printed the PREVIOUS call's total
END SUB
```

Three things had to coincide for the corpus to miss it: the value must be 32 bits (an INTEGER
accumulator is right), it must live in a `DataCell` rather than a promoted alloca (a `STATIC`, a
`SHARED` or a `GLOBAL` — `mem2reg` removes everything else), and the reload must survive to
scheduling, which with the optimizer **on** it usually does not. `BackendMemoryOrderingTests` pins
both the behaviour and the descriptor invariant it rests on. This is scheduling, so it is the x86-16
back end's alone — `--emit-c` and `--emit-llvm` consume the IR, which was correct throughout.

### Selection is not routing

The census reports two numbers, because the first overstates the second: `BackendProcs` also
**schedules and allocates**, and not every selected value can yet be preserved across a `CALL`.
`functions routed` counts the functions that survive both, and is the honest coverage
figure. It also splits the decline histogram into all functions versus *named procedures only* -
routing a module body (`main`) additionally needs the whole startup/exit sequence, so what blocks a
procedure is always the cheaper next increment. That split corrected a wrong reading of the earlier
histogram: the `rt_*` declines are **not** all `main`. 38 of the 47 procedure declines are calls to
runtime declarations, which makes the runtime-label bridge the ranking's next target.

### The runtime-label bridge

The IR declares the runtime C-style — `rt_print_str(ptr, i32)` — because the same IR also feeds the C
and LLVM back ends, where a runtime call really is a C call. `DosRuntime`, which the direct emitter
calls, is register-based and vintage-shaped: the string entry wants its address in `SI` and its length
in `CX`, and **nothing is pushed at all**. `Backend/RuntimeAbi.cs` is the mapping — one entry per
routine giving the label to call, where each IR argument goes (`Word`, `Pair` for `DX:AX`, or `Offset`
for the address of a literal), and what the routine destroys.

It is deliberately a short explicit table rather than a convention: each entry is a claim about a
specific hand-written assembly routine, and a wrong claim miscompiles silently. Everything unlisted
declines by name, so the census keeps ranking what to add next. Two supporting pieces came with it:

**And a claim about a routine that does not exist now fails where it is made.** `Assembler.Lbl` mints
a label for *any* name, so `CalleeLabel` used to hand the emitter a perfectly good `Label` for any
`rt_`-prefixed spelling and a stale row surfaced as "referenced but never bound" while the fixups
resolved — after every routing decision, naming a symbol rather than the row that invented it, and
taking the whole compilation with it. `CalleeLabel` now asks `RuntimeTrimmer`'s probe emission, which
already knows exactly which `rt_` labels the runtime defines, and answers null when the name is not
one.

The routing then has to ask the same question, because `ExternalCalleeDecline` skips `rt_` names
entirely and would let the refusal reach `MachineEmitter`, where nothing can decline any more.
`UndefinedRuntimeCallee` asks it of the **selected machine code** rather than of the IR, and that is
the point: the label a call carries is the selector's choice, not the IR's name — the bridge maps
`rt_str_from_i16` onto the runtime's `rt_str_i16`, and the selector names routines no IR declaration
mentions at all (`rt_trunc`, `rt_lmul`, `rt_pow2`). Asking the machine code covers both without a
second list to keep in step.

`BackendRuntimeCallTests` reads `CodeGenerator.UnboundRuntimeCallees` so a stale row fails a test the
moment it is written rather than the first time some program happens to call it. Checked both ways
with `rt_str_from_i16` pointed at a nonexistent label: the fixture reports it, and a `STR$` program
compiles with `main` declining rather than raising out of the emitter. Costs nothing — the corpus
census is unchanged at 263/263 functions and 161/161 module bodies.

- **`MOperand.DataOffset`** — the *address* of a data object rather than its contents. It resolves
  through the same codegen-owned data resolver as `DataCell`, so a routed `PRINT "HI"` takes the
  offset of the identical pooled literal a directly-emitted one would.
- **the trimmer needs no change.** `RuntimeTrimmer` seeds from the named labels emitted user code
  references and no user code bound — and a back-end `CALL` references that very label, so a section
  only a routed function needs survives trimming by construction.

The clobber set is the full caller-saved file. The print routines do in fact save and restore
everything they touch, but "in fact" is not "provably", and a claim one register too small
miscompiles a value that is never recomputed; narrowing it needs a mechanical check of each routine's
push/pop discipline standing behind it.

Constant signed QUAD printing is now on the bridge as well. Genuine PBC routes it through the
15-digit DOUBLE formatter even though the value remains an integer on x87. The selector writes all
four words of the `i64` constant into an eight-byte frame cell, `FILD`s that qword, and maps
`rt_print_i64` / `rt_fprint_i64` to `rt_print_f64`. A non-constant `i64` still declines: admitting one
before machine IR has a general 64-bit representation would silently truncate it.

At that point the conservatism was the binding constraint, and the census said so plainly: selection went
**15 → 38** functions, while routing went only **14 → 18**. The other 20 select and then lose their
allocation, because a parameter is live from the prologue and a value live across a `CALL` has no
register while there is no spilling. Spilling to the frame — not more selection — is what the ranking
points at next.

### A parameter BLOCK is a set of named cells, not an address to index

`ARRAY SORT` and `ARRAY SCAN` take every parameter from memory: the shared `rt_arpb` block and the
`rt_num_*` cells. The IR can fill those itself — the selector addresses any global whose name starts
with `rt_`, which is exactly what a runtime cell is — so the whole statement is stores plus a call,
with one exception. The descriptor those routines dereference opens with the SEGMENT its elements live
in, and a segment register is not a value the IR can name; it must also live where DS reaches it,
which a frame object of a routed function does not promise. `rt_arr_desc` (DosRuntime.ArrayDesc)
takes the near address, the bounds and the element size and supplies the rest — the same reason
`CSRLIN`, `VARSEG` and the bare `DEF SEG` became one-instruction routines.

The lesson worth keeping is how the *fields* are addressed. The first version spelled the block the
way the runtime does, as displacements off `rt_arpb`, which in the IR is a GEP: an address in a
register, and one register per field. A register holding a memory BASE is the one thing the spiller
cannot move, the scheduler hoists all the address materializations to the top of the block, and
filling six fields therefore wants six such registers live at once — one more than this machine has
to give. The function selected cleanly and then declined at allocation with **nothing in the machine
IR looking wrong**: every instruction reads correctly, and the only symptom is
`no register assignment, and nothing left that can move to memory`.

Naming each field in the runtime data (`rt_arpb_start`, `rt_arpb_count`, … — the same twenty bytes,
with labels) removes the registers entirely: each store becomes `MOV word [rt_arpb_start], imm`,
which is what the direct emitter writes anyway. A block the IR has to INDEX costs a register per
field; a block whose fields have names costs none.

### Spilling, rematerialization and live-range splitting

The allocation failure that matters on this target is not "six registers ran out". It is a `CALL`: it
destroys the whole caller-saved file, so a value live across one may sit in *none* of the six. Before
spilling existed, those functions were selected and then silently dropped — which is exactly what the
`selected` / `routed` split in the census was added to expose.

x86 is a memory-operand machine, so the cheapest spill needs no reload code: the value simply **is**
its frame cell, and every instruction that can legally name memory uses that cell.
`Backend/Spiller.cs` tries these forms in order:

- an incoming **parameter** is already in the frame where the caller pushed it, and an IR argument is
  an SSA value nothing writes — so the spill is free: the prologue copy disappears and the uses
  address `[BP+6]` directly (`MOperand.ParamCell`);
- any other value gets a fresh stack slot, and its defining instruction writes there.
- a read-only pointer parameter used as a base/index reloads from its incoming cell immediately before
  each dereference, because x86 cannot use memory as a memory-address base. Such a reload is itself
  recomputable while nothing in the body writes that cell (and no inline assembly could): an address
  `LEA` rematerialized next to a later use carries its read of the reload along, and without this the
  reload's range stretched to that use with no way to shorten it;
- a stable `LEA` address is rematerialized with a **fresh virtual register per use**. Reusing the old
  virtual id would leave one live interval spanning every call. Chained `LEA`/GEP addresses use the
  same rule recursively;
- O0087 also recreates immediate and symbolic-offset `MOV` values. The optimized attempt
  compares the recipe with direct frame-cell or split spilling through `TargetCost`; dependent
  `LEA` inputs must already be live at the insertion point. The plain fallback can extend a stable
  input's lifetime when necessary to allocate. Neither path clones flag-writing or memory-reading
  instructions, or addresses dependent on untracked physical registers;
- a value that would require an illegal memory-to-memory operand is split through one shared spill
  cell. Every definition receives a fresh virtual id and stores to the cell; every use receives its
  own reload. This includes out-of-SSA phi destinations with definitions in several predecessors and
  read-modify-write definitions, which reload before updating and store afterwards;
- an immutable argument whose use cannot name its caller-owned cell directly reloads immediately
  before each use.

### The spill loop terminates because a measure falls, not because a counter runs out

Two of those moves used to undo each other. Rematerializing one operand of an instruction inserted its
recomputed definition immediately in front of the use, which **displaced another operand that had been
rematerialized there** — `MOV [v_addr], v_const` reads a frame address and a constant, each is
recomputable, and putting either one beside the store made the other stop being "immediately preceded
by its definition". The two then took turns for ever: one round per swap, one fresh virtual register
per round, the instruction count never moving. Splitting had the milder version, where a fresh range
that still crossed a clobber was offered for splitting again. Neither is reachable from IR the
optimizer has been through, which is why they surfaced only when `--no-optimize` stopped running it:
five corpus programs took longer than twelve seconds each and `ARRAY.BAS` did not finish at all.

**Adjacency was the wrong question.** It is a proxy for the property that matters — that recomputing
the value again could not shorten its live range — and it is the wrong proxy the moment one
instruction has two recomputable operands, because only one of them can be adjacent. The rule is now
the **preparation run**: the stretch of instructions immediately before a use, each of which defines
exactly one virtual register that is named nowhere else in the function and clobbers nothing. Those
instructions exist only to make this one instruction's operands, so a definition standing anywhere
inside the run is as close to its use as recomputing can put it. Two operands prepared for the same
use are therefore *both* settled, and neither displaces the other.

The second half is where a new definition is inserted: at the **front** of that run rather than
immediately before the use. Nothing then lands between an already-settled definition and its use, so
settling one value cannot unsettle another — the count of unsettled uses only ever falls.

**`LinearScanAllocator.AdvanceSpiller` enforces that as a measure rather than trusting it.** Each move
runs on a copy of the function and is kept only if it lowers `Spiller.Progress`, the lexicographic
quadruple

1. **untouched values** — virtual registers present that the spiller has not moved yet. Every move
   *consumes* its subject (the id is replaced everywhere by fresh ones, or by a frame cell) and records
   every id it mints in `MFunction.MovedValues` at birth, so a first move on a value lowers this and
   nothing can raise it. This is the whole story for the two thirds of the work that never repeats;
2. **clobber crossings** — live ranges caught across an instruction that destroys registers. This is
   what a *repeat* split has to show for itself, and it is what tells the productive re-split of a
   still-crossing range from the one that only adds a cell;
3. **unsettled uses** — what a repeat rematerialization lowers, by the argument above;
4. **values present** — what a repeat direct spill lowers, since it mints nothing and its subject
   becomes memory.

All four are counts of things in the function, so the order is well-founded and the loop cannot run
longer than the initial measure. It also survives moves added later: one that settles nothing simply
never applies. Splitting is two moves rather than one (`SplitCrossingOne`, `SplitPressureOne`) because
a discarded move must leave the next *kind* to be tried, and a caller cannot try what it cannot name.

`LinearScanAllocator.BudgetFor` — one move per virtual register the function started with, plus 64,
capped at 512 — stays as a **backstop** rather than as the thing that stops the loop. Measured over the
whole corpus with the budget lifted out of the way, the worst function needs **174** rounds with the
optimizer on and **174** with it off (`DIFF14`'s module body), against a budget of 512 for a function
that size; `BackendSpillTerminationTests` pins both numbers and fails if any function ever reaches its
budget again.

**What one round costs (#970).** A round is one move, so a long procedure takes about one round per
value, and each round has to stay linear in the function or the rounds together are not. Three parts
were not. The spill test walked the whole function per candidate value, so a round in which many values
are refused (a parameter the body writes, a value named twice by one instruction, a memory base) walked
it once per refused value: `Spiller.SpillVerdicts` now answers every value from one walk. The crossing
count walked every clobber per live range: the clobber indices are ascending, so two binary searches
answer it. And one round measured the liveness of the same instructions up to four times - the
allocation sweep, the move tried on a copy, the progress measure of the move kept, which is the very
function the next sweep looks at: `LivenessAnalysis.Analyze` keeps its last answer and gives it again
for a function whose blocks hold the same labels, successors and instruction objects. Each answers
exactly what it replaced (`SpillerRoundsTests`, against the old spill test on random functions), so the
moves, and the code, are unchanged.

**How many rounds (#997).** Linear rounds still add up to a square when the number of rounds grows
with the function: a translated constructor that sets a table up per variant has a value recomputed,
spilled or split beside each of its calls, and one move per round walked the whole procedure once per
value (forty cases of the `SpillScalingTests` generator took 275 s). The first
`LinearScanAllocator.SingleMoveRounds` (32) rounds still make one move each, so every function that
needs no more allocates exactly as before. After them `RematerializeSome`, `SpillSome` and
`SplitCrossingSome` make up to `BatchFor(round)` moves - doubling from 2 to a cap of 65 536 - from one
analysis, and the batch is kept only when the measure falls, as every move is; otherwise the round
offers the single move. A value is taken in a batch only while that analysis still describes it:
recomputing and splitting change instructions only in the blocks naming the value they move, so a
later value must be named in no block touched yet (and, recomputed, read no virtual register; split,
not have been moved before); spilling rewrites in place, so a later value must share no instruction
with one already moved. The work then grows with the procedure rather than its square: 10, 20 and 40 cases
walk 354 050, 756 904 and 1 740 892 instructions, against four times as many per doubling before, and
forty cases build in 12 s. The other moves (local and per-region call splits, the pressure split) are
still one per round.

Refusing to rematerialize an already-rematerialized value was the obvious repair and was **not**
correct: measured, it took `DIFF36`'s module body from 122 virtual registers to 296 with the optimizer
ON and lost the allocation outright. The recomputation the ping-pong performs is doing real work as
well as looping, and the preparation run is the rule that tells the two apart — with it, `DIFF36`'s
body allocates unoptimized as well, which it did not before (257 → **258 of 258** selected functions
allocating under `Legalize()`; 262 of 262 under `Standard()`, unchanged).

Direct memory rewriting remains conservative: only instruction forms the emitter really has, and
never two memory operands in one instruction. Every spill cell is allocated at the value's widest
view, while each reference retains its own byte/word width. Machine booleans remain BASIC truth words
(`-1`/`0`); only genuine 8-bit values use `AL`/`CL`/`DL`/`BL`.

**The scheduler was manufacturing the pressure it then failed on.** Scheduling runs before allocation,
and a list scheduler with no reason to care about live ranges will happily hoist a value's definition
above a `CALL` — stretching it across the caller-saved file. A `CALL` is now a scheduling barrier:
nothing is gained by moving work across one on a target with no register renaming to hide a latency
behind, and this is what is lost. A call is a barrier, as is every explicit physical clobber: the
latter prevents fixed ABI setup such as `MOV SI,literal` from moving above virtual work that allocation
may later assign to `SI`. With the call barrier, routing went 22 → 32.

Together the two took routing from **14 to 32 of 139** corpus functions this round (38 select).

The current census is **142/164 programs lowered**, **230/240 functions selected**, **230/240
functions routed**, and **132/142 lowered module bodies owned end to end**. Allocation declines are
zero: all selected functions now survive scheduling and allocation. The last 19 required
multi-definition phi splitting, read-modify-write splitting, per-use parameter reloads, and
width-correct byte/word spill references.

### Strings and files on the bridge — and what the census was really measuring

Two more families joined `RuntimeAbi`, and between them they moved selection 38 → 66 and
allocation 32 → 51 of the corpus's 139 functions:

- **string constants.** The IR's `rt_str_const(ptr, i32) -> ptr` is the runtime's `rt_strmem`, which
  takes the bytes as `DS:SI` with the length in `CX` and answers with a handle in `AX`. That needed
  two additions to the table: a **result register**, and **presets** — the register-to-register moves
  a convention requires beyond the arguments, here the `MOV DX, DS` naming the segment the literal
  lives in.
- **files.** `rt_fopen` (`AX` = filename handle, `BX` = file number, `CX` = mode, `SI` = record
  length), `rt_fclose`, `rt_fcloseall`. `PRINT #n` has no per-file entries at all: `rt_fselect` routes
  the *console* routines at a file, and the caller resets `rt_curout`/`rt_colptr` afterwards. The IR
  models one call per printed item, so the select/restore pair wraps each item rather than the whole
  statement — the same observable column accounting, since nothing else runs between items. Runtime
  data cells (`rt_curout`, `rt_col`, `rt_colptr`) resolve through the same data resolver as module
  variables, so both paths write the identical words.

File I/O turned out to stand in front of almost every module body: 115 of the 136 battery programs
`OPEN` a file, because that is how the differential harness records its results. It was the single
blocker hiding behind the earlier `rt_str_const` count.

One caveat the numbers deserve: the census measures the back end's **capability** — what selects and
allocates. `CodeGenerator.BackendProcs` routes only entries of `model.ProcedureList`, so a `main` body
that now selects and allocates is still emitted by the direct path. Routing it needs the module
frame and the startup/exit sequence, and is the next structural step rather than another table entry.

### String concatenation and the 32-bit multiply

Two more, both taken from the register conventions the runtime documents at the head of its partials:
`rt_str_concat(ptr, ptr) -> ptr` is `rt_strcat` (`AX` = left, `DX` = right, result in `AX`, consuming
both), and a 32-bit `Mul` — which x86-16 simply does not have — is `rt_lmul` (`left DX:AX`,
`right CX:BX`, result in `DX:AX`). The multiply is not a table entry, because it is not an IR call at
all: `SelectWideBinary` emits the call itself when the pair form has no instruction. Each of the four
pinned loads declares the whole pinned set as its clobbers, so nothing live is parked in a register
the sequence is about to overwrite; the call then spills whatever else was live, like any other.

### Floating point declines up front — a latent half-load, closed

Selection sizes a scalar value from its bit width, and nothing in the scalar path asked whether the
value was a float. A `SINGLE` load therefore minted **one Dword virtual register and emitted a single
word-sized `MOV`** — half the value, carried on as if it were the whole one. Nothing reached it,
because float *arithmetic* declined earlier, but a plain `a! = b!` copy would have.

That is exactly the silent truncation 32-bit integers were found to have, and the lesson from that
one was that a coverage number is only worth having when every function under it is right. So the
guard is up front and blunt: any function mentioning a floating-point type anywhere declines with the
type named. It costs nothing today (the selected count did not move) and it is the single place to
relax when x87 lands.

With it in place, the census ranks honestly: **38 of the 70 remaining declines are floating point**
(25 × `f32`, 13 × `f64`) — the x87 stack, which is not a register file the linear-scan allocator
models, is now the largest single thing between this back end and the corpus.

### x87 — the values that do not live in registers

The shared 8087 sine/cosine/tangent routine loads π/2 and π/4 as raw 80-bit constants, using the
same significand as the integer-only software-x87 engine. Binary64 constants discard significant
bits before the reduction and are insufficient for MBF64 and EXT results. This fixes a native
DOSBox Staging MBF64 sine comparison against QuickBASIC 1–3; it does not establish every dialect's
software transcendental algorithm or make DOSBox 0.74's binary64 FPU an extended-precision oracle.

Floating point was the largest single blocker (38 of 70 declines), and it does not fit the machine
model at all: x87 computes on a **stack**, not in a register file the linear-scan allocator can hand
out. The answer is not to make it fit. Every float SSA value lives in a **frame cell**, and each
operation is bracketed `FLD ... FSTP`, so the x87 stack is empty again at every instruction boundary
and nothing the allocator models is involved. That is also where the direct emitter keeps a float
between operations, so the two paths agree on the representation.

- `FLD lhs; FLD rhs; F<op>P; FSTP result`. Pushing the **left** operand first leaves it in `ST(1)`,
  and the popping arithmetic computes `ST(1) op ST(0)` — so `FSUBP`/`FDIVP` come out the right way
  round. Getting that backwards is silent and wrong, which is why it has its own test.
- **Literals** resolve through the code generator's own float pool, which stores every constant as a
  qword double whatever its source precision. An unsuffixed literal is quantized to `SINGLE` before
  widening into that qword, so it has the identical bits the direct emitter loads. Constant FOR steps
  go through the same expression-lowering and coercion path instead of bypassing this source boundary.
- **Comparisons used as values** emit `FLD lhs; FLD rhs; FXCH; FCOMPP; FSTSW AX; SAHF`, then the same
  branch diamond integer comparisons use to materialize BASIC's `-1`/`0`. The x87 condition bits map
  to unsigned integer conditions. `FSTSW AX` exposes its physical clobber and `SAHF` its AX/flags use,
  so scheduling and allocation preserve the hidden hardware dependency.
- **`SIToFP`** parks the integer in a cell first (x87 reads integers from memory only), a word for an
  `INTEGER` and both halves of the pair for a `LONG`, then `FILD`s it at that width.
- **A float result** is left on `ST(0)` and deliberately *not* popped — "Results: AX / DX:AX / ST0 /
  string handle in AX".
- **Printing** goes to `rt_print_f32` or `rt_print_f64` by the **source type**. They share a body but
  set different significant-digit counts (7 against 15/16, and the dialect moves it), which is
  precisely the rendering the fidelity tests compare — by the time the value is on the stack the
  format is gone, so the entry has to be chosen from the IR type.

`MRegSize` grew a `Qword` that never names a register: it names a memory width, which is what an x87
load or store needs and what a word-sized reference would have silently halved.

Selection 69 → 81 of 139, routing 52 → 57.

### Extended and interpreter absolute value

`ABS(EXT)` lowers to `llvm.fabs.f80`, not an unsupported 80-bit integer bitcast. x86-16 selection
uses `MOpcode.Fabs` and emits the existing assembler's `FABS`; the operation clears the sign without
narrowing the significand or exponent. Scheduling marks it as an x87 stack operation, and stack
optimization models one required value with no depth change. The hosted native backend recognizes
the same intrinsic, while C and LLVM retain their standard `fabsl` / `llvm.fabs.f80` spellings.

`BackendExtendedAbsTests` checks every output byte for both signs of zero, the smallest normal and
subnormal values, a near-one value with its lowest significand bit set, and a maximum-exponent value.
The cases cover every Borland-family dialect, optimization off/on, SPEED/SIZE objectives and composed
absolute-value expressions. The ordinary optimization modes assert and execute both MZ and automatic
COM images. Each executable reaches verified Low IR with no routing decline.
`tests/diff/EXTABS.BAS` adds a genuine-PBC differential probe for ordinary EXT values, signed zero
and composition; the wide-range byte checks use the exact x87 execution harness.

GW/BASICA scalar floating literals and expressions also use EXT transport for `ABS`, just as their
negation does. Narrowing to an IEEE value first loses low MBF64 bits and changes tiny MBF32 values;
clearing the sign needs neither conversion. `tests/diff/gw/MBFABS.BAS` compares stored values, literals
and expressions at both widths against genuine GW-BASIC. The unit tests retain the complete captured
GW-BASIC 3.23 output file, including whitespace and DOS EOF, for optimization off/on in both interpreter
dialects. Raw zero-exponent cells with nonzero payloads remain a distinct compatibility gap: numeric
loading canonicalizes them before the arithmetic operation, unlike same-width storage copies.
The AST source writer preserves original floating literal digits and explicit suffixes, and binding
uses the effective `$COMPAT` dialect for MBF storage. Complete numeric and BYREF file captures now
round-trip through that writer for both interpreter profiles and default QuickBASIC 1–3. This is
not proof that the separate IR-to-BASIC writer reproduces every MBF storage layout.

### Default QuickBASIC 1–3 MBF storage and math

`HasMbfStorage` selects BASICA, GW-BASIC, QB 1.00, QB 2.00 and default QB 3.00/BCOM30. Syntax-family
checks remain separate. Alternate QB87/IEEE configurations are not implied by selecting default QB30.
The existing typed MBF conversions cover scalars, near static arrays, raw `MKS$`/`MKD$` and
`CVS`/`CVD`, BYREF procedure arguments, INPUT/READ, local function return cells, conditions and
floating FOR counters. Local function ABI results travel as F80 and are re-encoded by their caller.

What a procedure receives is a near address of an MBF cell - the variable's own for a variable or a
near array element, a temporary for anything else. QB 1–3 have no `BYVAL` (BASCOM 1.00 answers
`CALL S(BYVAL X!)` with a syntax error, QB 3.00 with "Missing right parenthesis"); a caller passes a
copy by parenthesizing the variable, `CALL S((X!))`. The parser dropped those parentheses, so the
callee wrote through to the variable - in every dialect, PB 3.5 included. A parenthesized variable is
now its own `ParenArgExpr` and reaches the parameter through the temporary-copy path, and the pb35
writer keeps the parentheses. `MBFABI` in `BackendEarlyQuickBasicMbfTests` (identical complete files
from BASCOM 1.00, QB 2.00 and QB 3.00) reads the bytes a callee sees through `VARPTR` for variables,
expressions, parenthesized variables, constants and array elements; `tests/diff/PARENARG.BAS` holds the
copy semantics to every compiled and interpreted battery with SUBs. Not covered: a genuine non-BASIC
object linked into the oracle (its template links only the runtime library), so the claim that an
assembly routine sees the same bytes rests on the shared near-address convention. QB 1–3 cannot
declare an external FUNCTION, so no software-MBF return ABI arises in these dialects.

Genuine BASCOM 1.00, QB 2.00/BCOM20 and QB 3.00/BCOM30 produce identical complete files for the
205-byte numeric battery, BYREF scalar/array battery, input/DATA/function battery, and FOR/control
battery. Tests retain the full files, including spaces, CRLF and DOS EOF. Separate GW-BASIC captures
distinguish SINGLE decimal/conversion ties (away from zero) from early QuickBASIC ties (nearest/even).
SINGLE formatting retains its display precision while computation uses F80 transport.

The captures use the default compilers and libraries below, identified by SHA-256. Their source
programs and complete expected files are retained in `BackendEarlyQuickBasicMbfTests`; the original
proprietary toolchains are not distributed with the tests.

| Original tool | SHA-256 |
|---|---|
| QB 1.00 `BASCOM.EXE` | `A42F5826D0754BD849E132EC0643C01932BCFD9F477BD9ADA31972BE3C8874C7` |
| QB 1.00 `BCOM10.LIB` | `9FB772EB86BE5F3C2B9D47E13C169E65D49FD319CBD2A3D1B88C1594D8E83F55` |
| QB 2.00 `QB.EXE` | `DBBBB4AB63CA49698418BB711DC530598C6AD011AE015C4E41C7F9402196154E` |
| QB 2.00 `BCOM20.LIB` | `611814F0D7D048FFD75DCAE9EF6834B935675869B3551425A50D301785912CF5` |
| QB 3.00 `QB.EXE` | `3A172FCEA306B2B5FAEB52B36C99AF0A5E26633E3A1DD21AF7A54F3623492BA3` |
| QB 3.00 `BCOM30.LIB` | `3D74061CD34417D1C342D32D1495C32B4E3D67C5014BD783CB7B36BD4EB19E5B` |

Early QuickBASIC DOUBLE math keeps 56-bit operands and results. Default GW/BASICA math narrows its
argument and result to SINGLE; the optional interpreter `/D` startup profile is not modelled here.
GW sine/cosine/tangent lowering converts Microsoft's MIT-licensed reduction and Horner polynomial
into ordinary typed IR, retaining raw MBF coefficients and explicit rounding effects. `$ROUNS`
discards all but three guard bits before nearest/even arithmetic rounding; an independent genuine
GW-BASIC multiplication capture distinguishes this from IEEE rounding. Native unoptimized MZ and
optimized COM match 59 of 60 rows in the broader trig grid; negative-zero raw encoding remains a
known disagreement, not a tolerance or a passing conformance claim.

The exact test CPU now reuses the integer-only software-x87 engine for transcendental operations,
instead of narrowing inputs/constants through host double. Its helper-state, scratch allocation,
subtraction and long-branch fixes are execution-tested. These approximations do not emulate a
particular Intel microcode revision; independent native DOSBox Staging comparisons remain necessary.
The numeric-print optimizer only reads host double when that conversion is exact. The IR BASIC
writer reconstructs non-binary64 F80 constants from exact 16-bit limbs rather than losing bits.
Raw-byte round-trips cover both optimization modes, extra significand bits, the smallest subnormal,
smallest normal, largest finite value, and signed zero. Negative zero uses the existing binary
`CVE` IEEE codec instead of textual unary minus or dialect-dependent `CVD`. NaN, infinity and
noncanonical EXT constants decline explicitly. General floating unary negation still lowers as
positive-zero subtraction; its signed-zero compatibility needs separate original-compiler checks
and is not established by these writer tests.

`SGN` explicitly converts MBF storage to EXT before choosing comparisons from the lowered arithmetic
type. Without that conversion, integer predicates from the non-ScalarType storage descriptor produced
invalid MIR and a mandatory routing decline; floating predicates alone still reject encoded MBF.
`BackendMbfSignTests` compares the complete genuine GW-BASIC 3.23 output for negative, zero
and positive SINGLE/DOUBLE cells, expressions and literals, with optimization off/on in GW/BASICA.
`tests/diff/gw/MBFSGN.BAS` adds that sign battery to the configured differential and routing census.

### Floating negation and shared software-FPU state

Unary IEEE negation lowers to `IrFNeg`, selected as `FLD; FCHS; FSTP` on x86,
not subtraction from positive zero. `FCHS` retains the loaded operand's precision
when arithmetic precision control is reduced. The 6502 backend flips the stored
sign byte; C and LLVM retain unary negation and `fneg`, respectively.

`BackendFloatingNegationTests` retains the complete 82-byte `NEGZERO.TXT` captured
from genuine QuickBASIC 4.50 BC.EXE and BCOM45.LIB under DOSBox Staging 0.83.
The compiler/library fingerprints are recorded beside the test. Constant and
procedure negation must reproduce that file with optimization off/on in COM and
MZ images. Raw-bit folding tests cover zero, finite boundaries, subnormals and
nonfinite values; compiled-C execution checks IEEE32/64 payloads separately.

Whole-program software-FPU policy is selected before entry and runtime emission.
This prevents an early hardware `rt_mkd` from reading a different stack from a
later software caller. The same engine owns inline x87, generated operations and
runtime calls. Repeated encoded operations and canonical arithmetic kernels share
near-call helpers. Their memory operands remain caller-relative; explicit SP/ESP
operands are not outlined. Carry-preservation tests cover inline and register/frame
operations; raw SP/ESP operands and mixed per-instruction policies remain unproven.
Local trampolines let `LOOP`/`JCXZ` cross expanded software operations
without assuming their bodies fit an 8-bit displacement.

`SoftwareX87RuntimeIntegrationTests` exercises COM/MZ record encoding, policy
aliases without an inline trigger, BYREF procedure frames, integer carry and
numeric printing. These checks establish those paths, not complete software-FPU
or dialect fidelity. General DOS runtime and numeric conformance remain open.

### Standalone MZ resident-size diagnostics

The standalone DOS MZ layout uses one near segment for code, data and runtime BSS.
After final assembler layout, `CodeGenerator` rejects a physical image or virtual
`rt_bss_end` beyond 65536 bytes rather than emitting wrapped offsets. Exactly
65536 bytes is the address-space boundary; COM keeps its separate PSP-adjusted limit.
The general MZ writer is not restricted to single-segment files.

`MzSegmentLimitTests` covers physical overflow with optimization off/on, runtime
BSS overflow, and executable small MZ images. The BSS regression previously
produced a 64607-byte file while its resident near data ended at 67335.
Arrays and fixed buffers lowered to stack allocas are not a runtime-BSS test:
frame-size, stack-overlap and linked-image multi-segment validation remain separate
requirements. This guard does not establish those broader layout properties.

### Mode-proven pixel runtime inlining

The native optimizing pipeline computes forward screen-mode must-facts through
`IrAnalyses.ScreenModes`. A successful constant `rt_screen_mode` establishes its
normal-edge mode. Joins require agreement from every reachable predecessor;
backedges converge before facts are published. Unknown calls, assembly, raw
memory access and port operations invalidate knowledge. Error-handler and
inline-assembly functions are excluded.
Non-BASIC call conventions retain their original calls rather than changing ABI through specialization.

For proven `SCREEN 13`, `PixelRuntimeInlining` supplies a small ordinary IR body
for `rt_pset_mode13`: calculate `y * 320 + x`, then call the volatile
`rt_pset_mode13_offset` store. The regular inliner exposes that arithmetic to
the shared scalar/loop passes. A 200-row regression verifies no multiply or
shift remains inside the loop: the packed offset advances as a recurrence.
Only the segmented video-memory write remains assembly; the old runtime formula
is reused, not replaced by a new graphics algorithm.

`PixelRuntimeInliningTests` checks agreeing/disagreeing joins, invalidating
backedges, fallback paths and COM/MZ execution. Its full `PIXELS.TXT` golden
capture comes from genuine QuickBASIC 4.50 under DOSBox Staging 0.83; compiler
and library fingerprints are retained beside the source.

This is a packed mode-13 slice, not general graphics conformance. Other modes
keep the mode-aware `rt_pset` fallback described below. The graphics fidelity contract
covers physical clipping, sprite layouts, array capacity, VIEW and independent graphics pages.
Complete historical error behavior and original-compiler comparisons remain open.

### IR-proven DRAW text

All DOS `DRAW` operands lower to a consuming `rt_draw` call. `DrawRuntime.Define` supplies ordinary
typed-IR definitions before the native SSA boundary, so the same middle-end and backend process the
interpreter, its numeric scanner and the shared movement operations. The only new assembly primitives
read a borrowed string byte and query the BIOS graphics mode. Module-owned `rt_` definitions resolve
to their generated labels; unresolved assembly-runtime declarations still require actual providers.

After string folding, `DrawStringSpecialization` expands supported complete text to shared operations
and removes its sole owned literal producer. For mixed text such as `"C9 R5;" + tail$`, a complete
leading movement sequence ending at `;` can inline, then `rt_draw_resume` interprets the joined handle
after that prefix. Expression evaluation and concatenation still occur before drawing; this does not
yet eliminate their allocation. The owned-prefix mode check releases the handle before raising an
error, including when a caller handles the error and resumes repeatedly.

`"R5" + tail$` stays interpreted because the tail can extend the number. A trailing B/N prefix also
prevents splitting. Arbitrary interior/suffix spans are not specialized. Shared handles, foreign ABIs,
conflicting storage/entries and error-handler/assembly functions keep their original calls.

`ProvenDrawTests` checks concatenation and case folding in explicit COM/MZ containers. Its eight-byte
`DRAW.TXT` capture for `"C9 " + UCASE$("r5")` matches genuine QuickBASIC 4.50 under DOSBox Staging 0.83;
compiler/library fingerprints are retained beside the regression.

`DrawMacroStateTests` retains a separate genuine capture for `B`/`N` before a colour change.
Both prefixes survive until the next movement, and combining them neither draws nor moves.
The parser implements movement, M, B/N, C, S, A/TA, P and binary X references with persistent state.
Numeric scanning skips spaces inside counts and retains QB45's terminator-dependent range check:
the fifth digit at EOF can bypass a bound that the same number before another command must obey.
TA accepts -360 through 360 and rejects out-of-range angles before changing state.
Explicit scale uses a WORD product followed by signed division by four, truncating toward zero;
startup unity is a separate fast path. Large or unsupported static text stays on this parser rather
than silently losing its errors. Parser and nested-X errors return a status and free owned strings
before the public wrapper raises. PAINT similarly returns a status to permit that cleanup.

`DrawMixedStringTests` and `DrawMacroNumericStateTests` retain genuine QB45 pixel/error files, checked
with optimization on/off and explicit COM/MZ containers. The mixed fixture also matches native
DOSBox execution in all four configurations. The compatible FreeBASIC reference and license are
recorded in `Runtime/THIRD-PARTY-NOTICE.FreeBASIC-DRAW.txt`; QB45-specific rules come from oracle runs.

This is not complete historical DRAW fidelity: arbitrary-angle rounding, DRAW interactions with
the shared viewport/page state, foreground-colour interaction, flood-fill limits and recursive-X
resource limits need broader oracle coverage. Binary references currently handle INTEGER/SINGLE numbers and string handles; DOUBLE/LONG
and MBF reference semantics are not implemented, and source `VARPTR$` lowering remains separate work.
Planar batching and further vertical/diagonal drawing kernels are still pending.

### Integrated packed graphics and ASM stores

The native path now combines direct Mode 13 pixel reads/writes, certified adjacent PSET/POKE packing,
solid horizontal LINE spans, filled rectangle rows, and PAINT's discovered scanlines. Runtime spans
query the actual mode and validate bounds; 8086 uses word fills and 386+ may use dwords with tails.
The same LINE/PAINT runtime entries serve interpreted and specialized DRAW commands.

The late pixel packer requires its explicit compiler-created proof on each input store. An ordinary
far store at A000h is not a packed-mode proof and cannot acquire a widened hardware write just from
its address. Late POINT loads carry `ReadsMemory | PerformsIo | Volatile`, preserving unused device
observations through the packer's final DCE. No general scalar optimizer runs after these transforms.

`InlineAsmPureStorePromotion` requires every source ASM block in a function to be a recognized,
flag/register-neutral MOV-immediate to private source-owned word storage. Escaped addresses, shared
storage, unknown instructions and error handlers retain the original opaque function boundary.

The x87 stack optimizer emits a typed `FldSt` machine operation for register duplicates. It must not
spell compiler-generated operations as source inline ASM: doing so re-enters source ISA policy and
can activate a different floating engine halfway through emission. Native and explicit software x87
duplicates now use the same assembler sink as their neighboring operations.

`GraphicsRuntimeIntegrationTests` compares combined pixel/POKE/span/DRAW output with captured QB45
bytes across 8086/386, optimization on/off and COM/MZ. `GraphicsSpanCodeShapeTests` checks the selected
repeat width; `PixelRuntimeProofTests` protects the proof and device-read boundaries. Dispatch-count
comparisons are advisory Performance tests, not claims about physical CPU cycles.

### Mode-aware pixel fallback

`rt_pset` and `rt_point` query the active BIOS mode before selecting their packed
mode-13 path. Other layouts use INT 10h pixel services rather than applying the
incorrect `y * 320 + x` formula to planar memory. Coordinates and the existing
runtime ABI are preserved; page zero remains the supported page.

`PixelModeFallbackTests` retains a genuine QuickBASIC 4.50 capture in which
`(320,0)` and `(0,1)` hold distinct mode-12 colors. The old packed calculation
aliased both to offset 320. The corrected runtime matches the captured file in
COM/MZ images with optimization off/on under native DOSBox Staging, and the
mode-13 edge-pixel capture remains unchanged.

The BIOS register contract is checked against the LGPLv3
[SeaBIOS implementation](https://github.com/qemu/seabios/blob/28aa46349b97ef0ebf742ae4fb9f9fad03578670/vgasrc/vgabios.c).
The runtime delegates framebuffer encoding to firmware; the test CPU models
logical mode-12 pixels and retains direct memory for mode 13. The DOSBox graphics
regressions additionally exercise physical clipping, VIEW, graphics pages and
sprite errors. They do not establish complete historical error semantics or
original-compiler equivalence for every adapter and graphics statement.

### Software-x87 helper state and precision execution

The integer-only software engine's transcendental routines keep live operands in ScratchA–D.
Arithmetic helper calls preserve those cells, and the transcendental integer/control/quadrant
scratch lies outside the arithmetic conversion temporaries. Finite subtraction now performs the
missing larger-left guard subtraction before normalization. Generated zero-count branches and
the multiword divide loop use 8086-safe long forms rather than out-of-range JCXZ/LOOP branches.

The test CPU's extended mode reuses those emitted integer kernels for transcendental instructions
and constants. Basic arithmetic still uses `Extended80`; fast mode still uses host-double
approximations. Executing the emitted software kernels avoids a second independently maintained
transcendental implementation, but cannot independently validate those same kernels. Genuine
compiler/emulator comparisons remain necessary, and the kernels do not claim to emulate an Intel
microcode revision bit for bit.

Raw instruction tests retain all five extended constant significands, a remainder below its
divisor, tangent's stack ratio and a logarithm whose input increment disappears in binary64.
Out-of-range FPTAN/FSINCOS tests verify C2, the unchanged argument, and the untouched neighboring
stack value: range refusal must not manufacture their ordinary extra pushed result.

### IEEE real procedure calls - declared width on the stack, x87 width between operations

The procedure bridge now admits BYVAL `SINGLE`/`DOUBLE` parameters and functions returning those
types. It preserves the direct emitter's BASIC/PASCAL stack ABI without pretending x87 values belong
in the integer register allocator:

- an incoming real remains in its caller-owned parameter cell, and `FLD` reads that cell at its
  declared dword/qword width;
- a call argument is first `FSTP`ed from its ten-byte SSA cell into a declared-width staging slot,
  both producing the IEEE stack representation and applying the language's parameter rounding;
- the staging words are pushed high to low, so the low word lands at the callee's parameter offset;
- a function returns its real on `ST(0)`, and the caller immediately `FSTP`s it into its own ten-byte
  result cell, leaving the x87 stack empty at the next machine-IR boundary.

The staging store and pushes also exposed a scheduler fact that register-only arguments had hidden:
`PUSH [memory]` reads its source as well as writing the hardware stack. The machine effect now says so,
preventing a push from crossing the store that produces its bytes.

This removes four census declines and moves selection/routing **205 → 209 of 233**, with whole-module
ownership **113 → 116 of 135** and allocation declines still at zero. The execution differential stays
at 234 participating, 228 agreeing, 6 emulator-limited, and 0 disagreeing because each newly owned
program already had another routed procedure and therefore already counted as participating.

### The remaining existing DOS string kernels

Three IR declarations were still declining even though the DOS runtime already contained exact
kernels for them. Their mappings are now explicit in `RuntimeAbi`, preserving the rule that no runtime
convention is guessed:

- `rt_str_compare(left,right)` is consuming `rt_strcmp`, with handles in `AX`/`DX`. Its word-sized
  `-1`/`0`/`1` result in `AX` is sign-extended with `CWD` to the IR's `i32` pair.
- `rt_str_mid2(value,start)` is `rt_strmid` in `AX`/`CX`, with the direct emitter's `DX=7FFFh`
  maximum-length preset.
- `rt_str_mid_assign(target,start,limit,replacement)` is `rt_midset` in `AX`/`CX`/`BX`/`DX`. It
  consumes the replacement, mutates the duplicated target, and restores that target handle in `AX`.

The tests pin every register, the preset, and the result extension, then execute dynamic INTEGER
positions through both optimized and unoptimized routed builds against the direct emitter. A true
32-bit position that cannot be proven to originate in a word still declines instead of being silently
truncated; its dialect-specific overflow behavior needs oracle evidence.

The four former decline sites become complete module bodies at this milestone: `DIFF02`, `DIFF40`,
`DIFF54`, and `STRINGS`. Selection/routing moves **209 → 213 of 233**, module ownership
**116 → 120 of 135**, and the corpus differential moves to **242 participating, 235 agreeing,
7 emulator-limited, 0 disagreeing**.

### Routing the module body

`BackendProcs` only ever looked at `model.ProcedureList`, so a `main` that selected and allocated was
still emitted by the direct path — the back end compiled *functions*, never a program. It now routes
the module body too. Three things follow from `main` not being a procedure:

- it takes no arguments, so the prologue loads none;
- it has no caller to `RET` to. `MachineEmitter.EmitFunction` takes an `onReturn` hook, and for the
  module body that emits the implicit `END` (`MOV AL,0` / `JMP rt_exit`) the direct path emits — the
  frame teardown and `RET n` would be both wrong and unreachable;
- it is not in `ProcedureList`, so the routing looks it up by name in the IR module.

Everything it calls must itself be routed, for the ABI reason the procedure fixpoint already covers.
`ON ERROR` and `CHAIN` disqualify it outright: both are emitted *around* the body by the direct path,
not inside it, so a routed body would silently lose them.

The census reports this as its own figure, because it is the one that matters for the goal: **25 of
the 106 lowered programs** are module bodies the back end can own end to end. That is the first time
the number has been anything but zero.

### A memory operand can name its own segment (`DIM … AT`)

`MOperand.Memory` was a base, an index, a scale and a displacement, all implicitly `DS` or `SS`. That
is every address a PowerBASIC program forms except one: `DIM a(…) AT segment` declares an array that
is a **view** of memory the program does not own — the text screen at `&HB800`, a BIOS area — and its
elements are reached through that segment and no other.

The SSA IR says it with `IrFarPtr(segment, offset)`, and the machine operand carries a `Segment`
register beside its base. Two decisions are load-bearing:

- the segment is part of the **operand**, not a `MOV ES, reg` instruction of its own. x86-16 reaches a
  non-default segment through a segment register, so the value has to be moved into `ES` before the
  access, and every gap between the two is a window for a later pass — scheduling, a spill reload, a
  rematerialized address — to put something in. `MachineEmitter` writes the move immediately in front
  of the instruction it belongs to; nothing upstream ever saw two things to separate. An x86
  instruction has at most one memory operand, so at most one segment is ever in play;
- a far pointer is **not** interchangeable with a near one. Only a load or a store directly through
  one selects; `TryOperand` finds no register for it anywhere else, so a `GEP` on top of one, a BYREF
  argument or a runtime-routine argument declines the whole function. That is not belt-and-braces:
  passing `a%(0)` of an `AT` array to a BYREF `SUB` lowered cleanly and the two back ends then
  disagreed about what the `SUB` had incremented, which is how the lowering came to refuse every use
  of an element address that is not the element's own value.

A constant offset folds into the displacement (`ES:[0020h]`), so a fixed-subscript sequence spends no
address register at all. The segment does need one — there is no `MOV ES, imm` — and sixteen far
stores in a row therefore supply sixteen independent `MOV reg, imm`, all of which the list scheduler
happily hoists to the head of the block. `Spiller.RematerializeOne` now recomputes a
`MOV reg, immediate` at each use for the same reason it already recomputed an `LEA`: it depends on
nothing, so a copy beside the use is free, and every live range collapses to one instruction.

`HUGE`, `VIRTUAL`, `EMS` and `XMS` route through the same operand, and they are the case that shows
the segment was never required to be constant — `FarMemory` materializes whatever value it is given.
`HUGE` hands it `base + (byteOffset >> 4)`, recomputed per element; the paged classes hand it the EMS
page-frame segment after `rt_emsmap2` has brought the right page pair into the window. The offset is
split into its 16-bit halves rather than shifted at 32 bits, because `SelectWideShift` walks a
register pair one bit per step and refuses a count above eight. See
[BACKENDS.md](BACKENDS.md) for what those classes still refuse.
### A QUAD in storage, and the two instructions that move eight bytes

A 64-bit integer has no register representation here - it would want four - so the selector used to
take a QUAD load down the *scalar* path, which sizes a value from its bit width and minted one
dword-sized register for it. That is half the value, silently, and the matching store wrote the low
half through a 386 operand-size prefix on a target that has no such instruction. Neither showed up
until `DIFF86`'s module body routed, because until then the call that consumed the value declined
first and took the whole function with it.

`SelectQwordLoad`/`SelectQwordStore` give a QUAD a frame cell of its own and move it with the only
unit that handles eight bytes at once: `FILD qword` then `FISTP qword`. Both directions are exact -
the x87 mantissa is sixty-four bits wide, which is precisely what an int64 needs - so this is a copy
and not a conversion. The copy happens at the LOAD, not at the use: an SSA load names the bytes at
that point, and re-reading the source later would see whatever a store in between had put there.
`ArgKind.SignedQwordSt0` then takes the cell as it already takes a literal's staging cell, and
printing a non-constant QUAD stops declining.

### MBF32 assignment overflow

An MBF32 store uses an IEEE single as a rounding intermediate, then adds two to its exponent byte.
An IEEE exponent of 254 or 255 cannot fit in MBF32; the former wrapped to a zero exponent and
made the stored value read back as zero. The store now raises Error 6 before writing it. This is an
assignment-conversion overflow: genuine GW-BASIC 3.23 accepts `1.7014118D38` as DOUBLE but traps
`X! = 1.7014118D38` under `ON ERROR GOTO`. The `tests/diff/gw/MBF32OVR.BAS` probe compares the
resulting file byte for byte.
The [GW-BASIC User's Guide](https://bitsavers.trailing-edge.com/pdf/microsoft/gw-basic/410130001-320-R01-0686_Microsoft_GW-BASIC_Interpreter_Users_Guide_1986.pdf)
documents the MBF32 exponent/sign layout; it separately describes non-trappable overflow during
expression evaluation.

### MBF32 values below IEEE's normal range

MBF32 represents some values that IEEE binary32 treats as subnormal. Routing an MBF32 value through
an IEEE SINGLE before its cell conversion loses precision, and the old store discarded every such
value as zero. The IR now keeps MBF32 conversions in x87 extended precision. For values near the
lower edge, the store doubles the x87 value twice before rounding to an IEEE single; its resulting
normal exponent is already the MBF exponent. This preserves the extra low bit an IEEE subnormal
intermediate would have lost. Before that rounding, an unrounded x87 exponent below `2^-128`
flushes to zero, even if rounding would have raised the value to the smallest MBF32 cell.
`tests/diff/gw/MBF32MIN.BAS` checks positive and negative `1D-38`, the smallest MBF32 value,
values just below it, and underflowing `1D-40` against GW-BASIC 3.23, including the cell bytes.

MBF32 loads construct the exact x87 encoding directly, using the same exponent-bias translation as
the MBF64 loader. Passing an exponent-1 or exponent-2 cell through IEEE single had corrupted its
magnitude or produced infinity. A GW-BASIC 3.23 oracle sweep checks every nonzero exponent with
both signs and a nonzero pattern in each mantissa byte. The load keeps all 24 significant bits.
MBF conversion calls also declare their AX pointer operand in machine IR, so physical-register
liveness accounts for that input; the same sweep guards the optimizer-disabled path.

Tiny `E` literals retain SINGLE source precision in BASICA/GW, where the parser previously applied
PowerBASIC's IEEE-range promotion rule. `X#=1E-38` now widens a 24-bit MBF value; `X#=1D-38` retains
56 significant bits. Literal conversion uses the explicit MBF precision boundary, and negation
preserves the transported x87 width instead of narrowing through IEEE single/double. Captured
`SGLIT.TXT`, `SGLWID.TXT` and `NEGPREC.TXT` from GW-BASIC 3.23 pin those observable bytes.

Same-width assignments and SINGLE-to-DOUBLE widening now move MBF storage through ordinary IR word
loads/stores instead of numeric conversion. This preserves all bytes, including a zero exponent's stray
mantissa/sign bits. Widening adds four low fraction bytes; the original sign/exponent word is unchanged.
All source words are read before any destination write, preserving self-assignment. Captured GW-BASIC
3.23 `RAWZERO.TXT`, `RAW64Z.TXT` and `RAWARR.TXT` cover scalar and near static-array copies with both
signs. The nonzero-exponent numeric-load sweep uses addition to exercise conversion rather than copying.

Raw exponent-zero cells remain a compatibility gap in narrowing and computed operations. GW-BASIC
rounds their payload on narrowing and treats some zero operations asymmetrically: `X!+0!` canonicalizes
such a cell, while `0!+X!` preserves it. The current numeric transport canonicalizes the payload on load.
Captured `RAW64Z.TXT` and `RAWZOP.TXT` establish those remaining distinctions.

### Interpreter numeric conversions

GW-BASIC distinguishes SINGLE arithmetic from conversion to SINGLE: arithmetic rounds exact ties
to even, while DOUBLE-to-SINGLE assignment and `CSNG` round ties away from zero. Decimal SINGLE
literals follow the conversion rule as well. `rt_mbf32_narrow` models that precision change as an
explicit extended-to-extended runtime call; its DOS ABI consumes and returns ST(0). The separately
trimmed `rt_mbfsng` routine rounds the x87 significand to 24 bits without passing through IEEE single's
exponent range. The usual MBF store still checks range and reports Error 6.

`CSNG` retains an extended transport after conversion, preserving MBF32 values below IEEE single's
normal range. `CDBL` likewise retains MBF64's 56 significant bits instead of narrowing an already-DOUBLE
value through binary64. Genuine GW-BASIC 3.23 `CNVTIES.TXT`, `CNVRANGE.TXT`, `SGLHALF.TXT`,
`CNVEDGE.TXT` and `MBFTIES.TXT` captures distinguish ties and their neighbors, both signs, tiny values,
underflow, overflow, significand carry and identity conversion. Every case runs with and without
optimization in both interpreter dialects.

The IR BASIC writer renders the precision change as power-of-two scaling in EXT temporaries, followed
by half-away integer rounding. It evaluates the input once and handles zero without taking `LOG2(0)`.
F80 declarations retain EXT rather than silently becoming DOUBLE. Execution regressions cover zero,
both signs, odd/even ties and their neighbors, a significand carry and MBF-range extremes. The generated
magnitude uses `SGN(x)*x`, retaining EXT throughout the calculation. These changes do not remove the
writer's existing MBF storage-layout limitation.

### MBF64 arithmetic and emulator precision

GW-BASIC 3.23 stores `1D0 + 1D-16` as MBF64 with low mantissa byte `4`; an IEEE binary64 addition
would lose that increment. The DOS image produces the genuine interpreter's complete output file in
`BackendMbf64Tests.Add_GivenFileWritingDoubleCells_ThenKeepsMbf64LowBitsInExactX87` when executed by
the test CPU's exact x87 mode. DOSBox 0.74's [C FPU implementation](https://sources.debian.org/src/dosbox/0.74-3/src/fpu/fpu_instructions.h/)
adds its `Real64` register values, so this particular compiled x87 addition reads back as zero in
DOSBox 0.74; the interpreter uses MBF software arithmetic and reads back four. A DOSBox-only numeric
differential cannot establish bit-exact 80-bit x87 behavior at this boundary.

GW-BASIC decimal DOUBLE literals retain their original spelling through parsing. An MBF64 digit
accumulator rounds each multiply-by-ten and digit addition before applying the decimal exponent;
the resulting value reaches the native backend as a ten-byte x87 constant. In GW-BASIC 3.23,
`1.0000000000000001D0` stores low byte `4`, while `1.00000000000000005D0` stores low byte `1`.
Rounding only the final decimal would disagree in the latter case. This covers literal conversion,
not every interpreter arithmetic or formatting path. The ten-literal exponent grid and 15-cell
boundary oracle are compared against complete GW-BASIC 3.23 MBF64 cells; run the compiled image in
the test CPU's exact-x87 mode for this comparison, since DOSBox 0.74 narrows the ten-byte constants.
The portable C emitter declines an exact x87 literal that cannot fit binary64 instead of narrowing
it or throwing an unhandled exception.

BASICA/GW arithmetic results also cross an explicit MBF conversion before their next consumer.
PowerBASIC retains its x87 intermediate precision. For `A#=1D0` and `B#=1D-16`, GW-BASIC 3.23 stores
the same MBF64 cell for `(A#+B#)-A#` as for a version that stores the addition first: seven zero bytes
and exponent `76`. Carrying the addition at x87 precision until the final assignment disagreed.
Typed MBF store/load conversions now preserve this rounding boundary through optimization, sharing
one scratch cell per precision in each function. Captured complete files also cover SINGLE
cancellation, DOUBLE multiplication/division/subtraction/power, intermediate underflow and Error 6
on intermediate overflow. These establish the tested arithmetic boundaries, not every software-math result.

### FIX and BCD: one of them is a float and the other is not

`@` and `@@` look like one feature and are two. A BCD cell is ten bytes of x87 extended, so its bits
ARE the value and it maps to `f80` with no conversion in either direction. A FIX cell is a scaled
INT64 - the number times ten to the power of `pbvFixDigits` - so it maps to `i64`, a read divides
and a write multiplies and rounds to the nearest integer.

That exponent lives in a RUNTIME cell, which is what decides the shape: the conversions are calls to
`rt_fixdn` / `rt_fixup` (both ST(0) in, ST(0) out, one new ABI row each), not arithmetic the lowering
folds. A compile-time divide by 100 agrees with every FIX program in the corpus and stops agreeing
the moment one assigns `pbvFixDigits` - which the direct emitter's literal-store fold demonstrates,
writing at two digits and reading back at four.

No new `IrCastOp` was needed for either. The storage-versus-value distinction MBF carries in the type
system is carried here by the type map plus `Coerce`, and the scaling by a runtime call the ABI table
already knows how to bridge - which also means the qword load and store above are what make it
selectable at all.

### Two cells the IR was inventing rather than sharing

Routing `DIFF20` and `DIFF16` each exposed a cell the IR had quietly given itself a private copy of,
and the corpus differential caught both by running the images rather than reading them:

- **`rt_erl`.** The direct emitter writes the line number into it at every NUMERIC line label when
  error handling is in scope; the lowering wrote it nowhere, so every handler asking `ERL` read a
  zero. Alphabetic labels do not count, which is PB's rule and not an omission.
- **`rt_pbv_fixdigits`, and every other PB internal variable.** `SlotFor` gave `pbvFixDigits` a frame
  slot of its own, so `PRINT pbvFixDigits` answered 0 while `rt_fixdn` - reading the runtime's cell,
  three instructions away - scaled by 2. Internal variables now resolve to their runtime label, which
  the data-layout bridge already addresses because it begins with `rt_`.

### Inline asm can name CODE as well as storage

The lowering binds each identifier in a `!` block to the storage it denotes, and refused the whole
block when a name bound to nothing. One class of name binds to nothing on purpose: the string-manager
routines PB publishes an inline-asm ABI for (`GetStrLoc`, `GetStrLen`, `GetStrAlloc`, `RlsStrAlloc`).
They are code, so there is no cell to pair with them and nothing about them depends on which back end
laid out the frame - the machine emitter resolves them to the runtime's own labels. `DIFF20` pushes a
string handle, calls `GetStrLoc` and reads the far pointer it answers with; every variable in that
block, the handle included, already bound.

### Both halves of "inline asm throws" are now closed

`Ir/Passes/Inliner.Run` used not to skip a callee with `HasInlineAsm`, and `IrCloner` has no case for
`IrInlineAsm` — it is deliberately opaque — so any `!` block inside a SUB small enough to inline
aborted the compile with `cannot clone IrInlineAsm`. `IsInlinable` now declines such a callee, on the
same argument `HasErrorHandler` already carried, and it costs nothing: the block is an optimization
barrier wherever it sits.

The second half was the one this section named and did not fix. Where the direct emitter reports an
inline-asm parse failure as a **diagnostic** (`CodeGenerator.InlineAsm.cs`), `MachineEmitter.EmitInlineAsm`
threw `NotSupportedException` — so text the assembler cannot encode ended the compilation instead of
producing an error message. It is a real program shape, not a hypothetical: `! LEA BX, GetStrLoc`
does it, and so do `INC`, `CMP` and `XCHG` against any of the documented string-manager exports.

The cause is two resolvers reaching different conclusions about one name. `IrLowering.LowerInlineAsm`
already proves the text parses, but against **its own** stand-ins, where a name that is neither a
variable nor a BASIC label answers as memory; at emission the same name is the runtime label it really
is, and `LEA BX, [BP+0]` is an instruction while `LEA BX, <label>` is not. So the block was admitted
as routable and the failure arrived where nothing can decline.

`InstructionSelector.SelectInlineAsm` now assembles the statement once more through `AsmNameKinds` —
which already answered the same symbol KINDS the emitter's `FrameResolver` will, and was being used
for the register-effect analysis only — and declines on a parse failure. The direct emitter then takes
the function and issues exactly the diagnostic it always did; the routed and unrouted images are
byte-identical for all four shapes. At that stage coverage stayed at 242/263 functions routed and
156/161 module bodies owned in production, with 262/262 selected and allocated.

## The x87 stack is not in the machine IR

`MInstrEffect` names registers, flags and memory. It has no name for the x87 stack, so nothing an x87
instruction does to it appears in its descriptor: `FADDP` and `FSQRT` take no operands and touch no
memory, and to a scheduler reading effects they depend on nothing at all.

That produced two miscompiles. An `FSQRT` was moved past the `FSTP` that captured its answer, so
`SQR(16)` printed 16 - visible only once a call landed between the two, because until then there was
nothing to reorder against. Later a `FADDP` was moved out from between the `FLD`s that set up its
operands, so a DOUBLE accumulated round a loop printed the addend instead of the sum; that one was
latent in the float binary path from the start and surfaced when float phis put enough x87 in one
block to give the scheduler a choice.

Both were first patched by declaring the instruction to read and write memory. That worked, was untrue,
and over-ordered: it pinned every unrelated integer load and store against every x87 operation. The fix
in place now names the real resource - `MOpcodes.UsesX87`, and `MachineScheduler` orders any two x87
instructions against each other and against nothing else. The effects are truthful again.

Anything added to the x87 opcode set must be added to `UsesX87` at the same time; `MachineSchedulerX87Tests`
covers the current set.

## `ptrtoint`: an address read as a number

`VARPTR(x)` is the offset of a variable, and on this target a near pointer **is** that offset — the
direct emitter answers it with one `LEA AX, cell`. So the IR needs no new operation for it: the
lowering forms the same address `VARPTR32` forms (`AddressOfStorage`, which addresses a variable, a
static-array element, a record field or the place another pointer points at) and casts it with the
`IrCastOp.PtrToInt` the verifier and the C and LLVM emitters already understood. The operand is
addressed, never loaded, which is what makes `VARPTR` of a string name the handle's cell rather than
its characters.

Selecting the cast costs no instruction. A frame object already has its address in a virtual register
— its own `alloca` emitted the `LEA` — so the cast is a **rename**, the same change of view the
`Trunc i16 -> u8` form performs when a byte is the low half of the word already holding it. A
module-level or `STATIC` variable is a data *label* rather than a register, so there is nothing to
rename and its offset is materialized as `MOV dest, OFFSET cell`, exactly as an indexed access into
the same object already does. Anything else declines rather than guessing an address.

One consequence is worth stating because it is load-bearing rather than incidental: `Mem2Reg` promotes
an `alloca` only when every use is a direct load or store of it, and a `ptrtoint` is neither. Taking a
variable's address therefore pins it in memory for the whole function, which is precisely what makes
`POKE VARPTR(v), n` reach `v` at all.

`LOWLEVEL.BAS` joins the IR path with this — **156/164 programs lowered, 251/256 functions selected
and routed, 151/156 module bodies owned**, on 283 corpus comparisons with no disagreement. Its own
module body still declines at *selection*, and for an unrelated reason: `!JNZ AddLoop` names a BASIC
label from inside an inline-assembly block, and the binding pass binds variables.

## `indirectbr`: a branch the CFG can still describe

`CODEPTR32(SomeLabel)` and the `GOTO DWORD` / `GOSUB DWORD` that consume it are the one construct in
this family that needed a new IR **instruction**. A label is an `IrBasicBlock`, not an addressable
value, and `IrBr` / `IrCondBr` / `IrSwitch` all take block targets — none of them can branch to a
number. Half the machinery was already there, because `ON ERROR` needed the same two things:
`IrBlockAddress` (a constant naming a block) and `MOperand.BlockOffset` (the offset of a block's own
label, which only the assembler knows). What was missing was the branch.

`IrIndirectBr(address, targets)` supplies it. The address decides where control goes; the target list
is how the **CFG stays true** — every block whose address the function takes is listed as a successor,
so reachability, liveness and phi placement all see edges to the blocks a computed jump can land on.
That is the difference between this and the `ON ERROR` trade next door: a handler is entered through
an edge no graph can draw, so `IrFunction.HasErrorHandler` takes the whole function out of the
optimizer. A computed jump *can* be drawn, so it is, and the function stays optimized. The lowering
lists every label of the function — a superset, since `CODEPTR32` of a label can only name a label of
the function it is written in, and a superset is sound where a missing target is not. A function with
no labels declines rather than being given an empty list.

Selection is one instruction on each side: `MOV dest, OFFSET lbl` for the address (`ptrtoint` of a
block address), `JMP reg` for the branch, and the `inttoptr` in between is a rename for the same
reason `ptrtoint` is. `CODEPTR32` pairs the offset with `CS` in the high word, which is what the
direct emitter writes; joining them needs a 32-bit shift by sixteen, which on a register pair is not
a shift at all but the two halves changing places — two `MOV`s where the bit-at-a-time loop would
have needed thirty-two steps.

One rule falls out of taking a block's address and is not optional: **a block whose address is taken
cannot be merged away or dropped**. It is the one property of a block carried in a *value* rather than
in an edge, so no CFG rewrite can see it. `IrFunction.AddressTakenBlocks` names them, `SimplifyCfg`
refuses to merge one into its predecessor and treats them as reachability roots, and `Sccp` does the
same. Without it, `CODEPTR(Here)` of a label with nothing in it emitted a `MOV AX, OFFSET lbl.Here`
for a label the emitter had already deleted. `IrCloner` now rewrites a block address into the copy's
own block for the same reason.

`DIFF11` joins the IR path with this — **157/164 programs lowered**, still 283 corpus comparisons with
no disagreement. Its module body declined at *selection* for a while longer, on a limitation that
predates all of this and has nothing to do with code pointers: a plain two-`GOSUB` body did not route
either, because the shared `RETURN` dispatch block is created after the continuations that use its
`GEP` and the selector walked blocks in list order. See the next section for what that cost.

An address printed as a NUMBER usually will not route, and that is nothing to do with `VARPTR`: PB
computes integral `+`/`-`/`*` in floating point, `VARPTR` answers a `WORD`, and `IntegerRecovery`
only closes a float-shaped tree whose leaves are `sitofp` — an unsigned leaf (`uitofp u16 -> f80`)
stops it, and the selector has no form for that conversion. Widening the addresses to `LONG` first
(`p1 = VARPTR(a%(1))`) keeps the arithmetic on the integer path.

### `VARSEG` is the other half of the pair, and it was answering `DS` for everything

`VARPTR` above is careful about which cell it names. `VARSEG` was not careful about anything: it
lowered to one unconditional `rt_varseg` — `MOV AX, DS` and a `RET` — and **never looked at its
operand**. That is the right answer for every place a PB program can name except an array element,
and it is wrong for two of those in opposite ways:

| operand | direct (`place.Far ? ES : DS`) | routed, before | genuine PBC 3.50 |
|---|---|---|---|
| a scalar, a UDT field, a static array's element, a string's handle | `DS` | `DS` | the data segment |
| an element of a DYNAMIC array | the array's block (#954) | `DS` | `DS + 3144` |
| an element of a `DIM … AT` array | the `AT` segment | `DS` | the `AT` segment |

`DEF SEG = VARSEG(a%(k)) : PRINT PEEK(VARPTR(a%(k)))` over a dynamic array prints the element direct
and a byte of the program's own data routed. Both non-DS rows are decided **before** any address is
formed, which is what makes them cheap: a dynamic array's block has one segment, held in its descriptor, and an `AT` array's is the compile-time constant its
`DIM` named. `HUGE`/`VIRTUAL`/`EMS`/`XMS` decline instead — their segment is recomputed per element
from the byte offset or from the EMS window, so there is no one answer and inventing one would be the
same defect again.

The operand is nevertheless **addressed**, and that was the second half of the same fault. The
lowering's comment said `VARSEG` never evaluates its operand — which is a reasonable thing to believe
and is not what either reference does. `EmitVarPtrSeg` calls `EmitPlace` before asking about the
segment, and the oracle agrees: `VARSEG(a%(Side%(1)))` calls `Side%` once. Answering out of the
symbol alone skipped the call — and, in the loud version of the same omission, the `$ERROR BOUNDS ON`
check on that subscript: `VARSEG(a%(9))` over `a%(0 TO 3)` stopped the direct build on Error 9 and let
the routed one run to the end. A subscript that is not evaluated is a subscript that is not checked.
The address is formed and discarded; the pure half dies with DCE.

**And a pointer VARIABLE cannot hold a far-heap address at all.** `p = VARPTR32(a%(k))` over a
dynamic array handed one to a near cell, so the address space was dropped on the way in. `@p` masked
it — `mem2reg` had promoted the slot, so the first dereference still used the far value — and `@p[1]`,
a `GEP` the pointer's own near type governs, read DGROUP: `33 44` direct, `33 -16448` routed. It
declines now, the way the `AT` and paged classes already did one level down in `ElementAddress`; the
reason it got through is that a far-heap pointer is an address SPACE rather than an `IrFarPtr`, and
nothing on that path was asking.

All of it is `IrLowering`, so the `VARSEG` half reached `--emit-c` and `--emit-llvm` too.
`BackendPointerTests` holds the six cases, five of which fail on an unfixed tree; the near-storage
row passes either way on purpose, since it is the one a heavy-handed repair would break.

## Dynamic array storage: an address space, not a pointer that happens to be elsewhere

`rt_arr_alloc` was the last selection decline that read as a pure signature question. The IR declared
`rt_arr_alloc(i32 count, i32 elementSize)` because the same declaration also feeds the C back end,
where such a function exists; the DOS runtime's routine takes ONE dword — a byte count — in `DX:AX`.
`RuntimeAbi` maps arguments to registers and cannot multiply, so no row could express it.

The reconciliation is that the byte count is formed in the LOWERING (`IrLowering.ArrayBytes`), and both
runtimes take bytes. The element size is a compile-time property of the source type, so the multiply
belongs where the type is known, where it folds to a literal for constant bounds, and where it can be
done at 32 bits. That last part is not incidental: 20000 LONGs is 80000 bytes, a 16-bit product says
14464, and the difference between the two is a program that writes 65 KB past the end of its array
versus one that gets the runtime's refusal. The `_ptr` entries stay count-based for the opposite
reason — their element is a target pointer, whose width only the runtime knows.

That refusal is the run-time error genuine PBC 3.50 raises (#980): a block of 64 KiB or more is error 9
(`rt_err_arr_big`), one DOS has no room for is error 7 (`rt_err_arr`). Under `ON ERROR`
both go through `rt_raise` to the handler, and `RESUME NEXT` continues after the failed `DIM`/`REDIM`;
without a handler the program still ends with `OUT OF ARRAY SPACE`.

Since #954 each array is a DOS block of its own; the paragraphs below describe the one-segment heap
this started from. `FarPointerSplitting` (docs/IR.md) took the place of the segment cell for them.

### The part that was not a signature question

Closing the signature alone routes both programs and **miscompiles**. The block `rt_arr_alloc` answers
with is an offset into `rt_arrseg`, a segment 128 KB above the program; the back end had no way to say
so, so every element access came out `MOV [BX], AX` against `DS`. It printed the right numbers — an
element written and read through the same wrong address round-trips perfectly — while writing over the
program's own code. A 2000-element array put 8000 bytes across `DS:0000`–`DS:1F40`, which is the PSP
and the runtime's already-executed entry stub, and the test still passed.

What was missing was not a table row but a distinction: a pointer into the far array heap is a
different KIND of pointer. `IrType` gained an `AddressSpace` (docs/IR.md), `rt_arr_alloc` answers in
space 1, the descriptor cell is allocated as one, and a GEP inherits it from its base — so the fact
survives a phi, a load and an index without the back end re-deriving it. `MOperand.Memory` gained a
`SegmentCell`, and `MachineEmitter` reloads `ES` from it immediately before the access. Emission, not
selection: the load and its use are then adjacent bytes, so neither the scheduler nor the spiller can
put a call between them.

`ARRAY.BAS` becomes the 152nd owned module body, selection moves **251 → 253 of 255** and the corpus
differential **283 → 285 agreeing, 0 disagreeing**.

### What routing ARRAY.BAS uncovered: a reserved register nobody spoke for

`pts(2) = pts(1)` between two elements of a static UDT array came out as zeros. The defect predates
this work — it reproduces at the branch point with no dynamic array in the program — and was invisible
only because `ARRAY.BAS` declined at selection before reaching it.

The staging for `rt_memcpy` is `MOV DI,dest / MOV BX,SS / MOV SI,src / MOV DX,SS`, and each move
carries the registers filled so far as its clobber list, so a value live ACROSS the sequence avoids
them. But a value defined and consumed entirely INSIDE the sequence is live across none of those moves,
and nothing spoke for it. The spiller puts values exactly there: rematerializing the source address
placed `LEA v,[BP-30]` between the second and third move, its one-instruction interval saw no clobber,
and BX — holding the destination SEGMENT — was the first register free. `rt_memcpy` then wrote ten
bytes into a segment made out of a frame offset.

Every instruction was defensible on its own, which is the signature of a reservation with no owner.
The fix is in `Spiller`: anything it inserts claims the staging pending where it lands
(`WithPendingStaging`), for rematerialized addresses, argument reloads and split reloads alike.

## `USING$`: PRINT USING captured into a string

The runtime's print routines all consult one cell, `rt_capmode`: zero writes to the current output
handle, anything else appends to `rt_capbuf` and counts in `rt_caplen`. That is what already makes
`STR$` the printed form of a number rather than a second formatter, and it is the whole of `USING$` —
the same field emission `PRINT USING` performs, run with the output pointed at a buffer.

So the lowering is composition: `rt_capon`, the shared `EmitUsingBody`, `rt_capoff`, which hands the
captured bytes back as a string handle. The two halves are new **routines** (`DosRuntime.Capture.cs`)
for the reason `rt_lpon`/`rt_lpoff` are: the direct emitter writes the four instructions inline, and
a store of one runtime cell's *offset* into another is not something the IR can say. Neither emitter's
output moves; there is now somewhere to `CALL`. They are declined by the C back end alongside
`rt_using_field`, because a stub cannot have the property that matters — that `rt_print_*` stop
reaching stdout while it is on.

`DIFF14.BAS` does **not** join the IR path on the back of this. Its decline moves to the next
construct in the same program, `EXIT FAR`, so the program count is unchanged and only the reason is.
(It joins the path when `EXIT FAR` lowers, below — and stops one level further on, still short of
routing.)

## A BASIC label inside an inline-assembly block

`!JNZ AddLoop` names a **label**, not a variable, and the binding pass bound variables. Everything the
answer needs was already here: a label is an `IrBasicBlock`, its address is the `IrBlockAddress` that
`ON ERROR` and `CODEPTR32` are named by, and the machine operand for it is the `MOperand.BlockOffset`
those two already select. So the lowering binds the name to a block address, the selector answers with
the block's offset instead of a frame cell, and `MachineEmitter` hands the assembler an
`AsmSymbol.OfLabel` rather than an `AsmSymbol.OfMemory`. The keep-alive rule comes free: an operand
that is a block address makes the block address-taken, which is exactly what `SimplifyCfg` and `Sccp`
already consult before merging or dropping one.

The part that was not free is the **probe**. Names are collected by assembling the text against a
throwaway target with a recording resolver, and that resolver answered every question with a memory
stand-in — which is right for `MOV n, AX` and fatal for `JNZ AddLoop`, because `JNZ [BP+0]` is not an
instruction. The parse failed, and a failed parse is reported as "a name in it is not a variable this
pass could bind" — so the block declined for a name it could in fact bind. The probe now asks the
lowering which kind each name is, and reaches the same conclusion the real resolver will.

`LOWLEVEL.BAS` does **not** route on the back of this, and the reason is worth writing down because it
is a defect rather than a missing feature. Its module body now declines one construct later, at
`BIT(s, 2)`: a function with inline asm is skipped by the optimizer whole, so the shift count is still
an unfolded `IrCast` of a constant where `SelectWideShift` wants a constant. Behind *that* sits a real
disagreement, pinned by `InlineAsm_GivenARegisterHeldAcrossABasicStatement_ThenTheTwoPathsDisagree`:

```basic
! MOV CX, 5
n = n + 1        ' the allocator puts n+1 in CX
! MOV r, CX      ' ...and the asm's 5 is gone
```

The direct emitter computes through `AX` and so leaves `CX` alone by luck rather than by contract; the
back end's allocator has no way to know the text cared about a register, and `MInstrEffect`'s clobber
list says only that nothing of *ours* survives the block — not that something of *theirs* must. No
label is involved, and a function shaped like this routes today. LOWLEVEL is shaped like this, so
whoever removes its `LShr` decline turns a decline into a corpus **disagreement** unless this is fixed
first.

### Three gaps behind one decline: `pointer: IrGep has no register`

One row of the coverage census, `DIFF11.BAS::main`, was three independent gaps stacked on top of each
other. Each was invisible until the one above it was closed, which is what a census row looks like
from the outside: it names the *first* thing the selector tripped over, not the only one.

**The index of a typed GEP was never scaled.** Most array elements reach the selector as a
byte-offset `GEP`: the lowering already multiplied the flattened subscript by the element's size,
because that size is a property of the source type and the same on every target. An array of dynamic
`STRING`s cannot be lowered that way — its elements are *handles*, and a handle is two bytes here and
eight on a 64-bit host — so the lowering emits an element-indexed `GEP` and leaves the multiplication
to whoever knows the answer. The selector was not one of them and declined outright, which took every
module body that so much as read `a$(i)` with it. It scales the index itself now: a constant folds
into the displacement and costs nothing, a runtime index is shifted into a temporary of its own (a
copy, because the index is an SSA value whose other uses still want it unscaled), and a stride that is
not a power of two is a multiply. `[base+index]` on this target has no scale factor, so the shift is
not an optimization — it is the only form there is.

**The selector walked blocks in list order, which is not dominance order.** SSA promises a definition
*dominates* its uses. It promises nothing about the order the blocks happen to sit in `fn.Blocks`,
and `GOSUB` is where the two part company: the dispatch block is built at the first `RETURN`, so it is
listed *after* the continuations its switch reaches. Once CSE commons the address the dispatch pops
from with the one a continuation pushes to, the definition sits in a block listed after its use, the
selector reaches the use first, finds no register, and declines a function that was never ill-formed.
Selection now runs in **reverse postorder** (`IrDominators.ReversePostorder`, with anything
unreachable left where the function lists it), which places every block after every block that
dominates it. It is free elsewhere: terminators here are always explicit jumps — nothing falls through
to the next listed block — and liveness is a control-flow dataflow, not a scan of the list.

**An `unreachable` that is not already closed still needs an instruction.** The default arm of the
`GOSUB` dispatch is `unreachable`, and an empty block falls into whichever block is laid out next. It
emits a `RET`: the one instruction that is always available, always terminates, and is never taken.

Then the corpus differential earned its keep. Reordering the blocks changed nothing about the
instructions and everything about the *pressure*, and `DIFF03` — `Fact&(7)` — began answering
`330306480` where it had answered `5040`. That number is `5040 * 65537`: the high word of the result
had become the low word. The epilogue is

```
MOV AX, lo
MOV DX, hi
```

and the allocator had put `lo` in `DX`. **Liveness only tracks virtual registers, so a write to a
physical one is invisible to it** — nothing stopped a live value from sitting in the very register a
pinned move was about to overwrite. Under the old layout those two values were spilled and the
sequence read them back from the frame; under the new one they stayed in registers and the hole
opened. It was not new, and it was not confined to returns: every runtime-ABI call sets its arguments
up the same way, and only the allocation it happened to get had been keeping them apart.

`LinearScanAllocator.PinnedByIndex` closes it. Every instruction that writes a *named* physical
register contributes that register — its whole word, since writing `AL` destroys half of `AX` — at its
own index, and a value whose live interval spans that index cannot be given it. Read over
`[start, end)` rather than the call clobbers' `[start, end]`, because a value whose last live point
*is* the pinned move is the value being moved, and `MOV AX, AX` is not a loss.

Together: **256/259 functions selected and routed, 156/159 module bodies, 159/165 programs lowered,
293 corpus comparisons with no disagreement.** One census row, three gaps, and one latent miscompile
that had been waiting for a change in register pressure to surface.

## The other half of a pinned register: the one being READ

`PinnedByIndex` says "nothing of yours may survive this point". It took two dynamic arrays sharing
storage to notice that the opposite statement — "something of mine arrived earlier and must still be
here" — was never made at all.

A `REDIM` with a runtime bound is `CALL rt_arr_alloc` and then the `MOV v, AX` that takes the block
address out of the result register. The call's clobber list stops a value living *across* the call,
and the extraction move writes only a virtual, so an instruction scheduled between the two conflicts
with nothing — which is exactly what the scheduler did with an unrelated `MOV v2, [BP-2]`. The
allocator then gave `v2` the `AX` the result was sitting in, and the array's data pointer became the
frame word: the constant `10`, which promptly aliased the next allocation's block.

`InFlightByIndex` is the mirror. Every physical register named as a *read* is marked over
`[producer + 1, reader - 1]` — the producing instruction being the nearest earlier named write or
clobber, or the block head when there is none — and a value live anywhere inside that window cannot
be allocated it. Both ends stay outside deliberately: the reader itself must remain free to take the
register it reads, because `MOV AX, AX` is the coalescing every routed call result depends on.

It needed a very particular shape to surface — a window, and something independent that the scheduler
could put inside it — which is why the whole differential corpus ran clean over it and only two
dynamic arrays in one body found it. `BackendDynamicArrayAliasTests` keeps both.

## Scheduling is not free on six registers

`DIFF56`'s module body was the last function in the corpus that selected and did not allocate. It sums
a static array into a `LONG`, and the census reported it as an allocation decline by name.

The selector's own order is fine. It writes the accumulation serially — load an element, sign-extend it
into a register pair, add the pair, move on — which wants four registers at a time however long the
array is, and it allocates unchanged. What does not survive is the SCHEDULED order. With constant
bounds the loop is unrolled, so all ten loads read only frame addresses and are ready at the top of the
block, and the list scheduler prefers memory work: it issues every one of them there. Ten live values,
six registers.

Nothing downstream could undo that, which is why it declined rather than merely spilling. A loaded
element's defining instruction already carries a memory operand, so direct spilling would make the
instruction memory-to-memory; and with the loop unrolled there is no `CALL` between the load and its
use, so live-range splitting — which only looked at values live across a clobber — did not offer it a
candidate either.

**`MachineScheduler.CostsRegisters`** computes the peak number of simultaneously live virtual values for
the proposed order and for the written one, and discards the proposal when it exceeds the register file
having started below it. The gate is the file rather than "no increase at all", so a block whose peak
stays within six keeps every schedule it used to get: this can only refuse an order that was not going
to be allocatable. Physical registers are excluded because they are already pinned — an ABI staging
window is a scheduling barrier through its clobbers.

This is the general form of a rule the `Conflicts` predicate already stated for one case. A `CALL` is a
scheduling barrier there precisely because hoisting a definition above one stretches its live range
across the whole caller-saved file; the pressure a `CALL` makes was simply the only kind that had been
noticed.

### The other half: pressure the scheduler did not create

Splitting a live range was reachable only for a value live across a full-register clobber. That is the
pressure this target creates by itself, and splitting one is self-limiting because the fresh ranges no
longer cross the call. Plain pressure has no such shape: four `LONG` accumulators are eight words with
no call anywhere near them, and each is defined by an instruction that already reads memory.

`Spiller.SplitPressureOne` now runs over ordinary live ranges once the clobber-crossing pass
(`SplitCrossingOne`) finds nothing. The order matters — a function that routes today takes exactly the
transformation it took before, because the new pass is only reached where the old one gave up.
Termination comes from `MFunction.MovedValues`, the set of virtual ids the spiller has already moved
plus everything it minted: re-splitting one of those could only add another store and another reload
without shortening anything, so the pressure pass never offers one, and the set of ids it can offer
therefore shrinks strictly with each split. (The clobber-crossing pass *does* offer them, because there
a second split is sometimes the one that lands — see "the spill loop terminates because a measure
falls" above for how the two are told apart.)

Both repairs are load-bearing and neither subsumes the other. The unrolled accumulation routes with the
splitting pass alone, but at the cost of a store and a reload per element that the scheduler gate makes
unnecessary; a procedure holding four `LONG` accumulators at once declines with the gate alone, because
that pressure is in the selector's output and no scheduling decision put it there.

At that stage selection stayed at **257 of 259**, routing moved **256 → 257**, module ownership moved
**156 → 157 of 159**, and allocation declines reached **zero for the whole corpus**. The execution
differential moved to **295 agreeing, 0 disagreeing**; the current census is recorded below.

### The value nobody could see: a physical register between its definition and its read

Liveness here tracks **virtual** registers, which means the `DX:AX` a `CALL` leaves behind is not a
value at all as far as the allocator is concerned. The selector emits the `MOV` that takes the result
out immediately after the call, and that adjacency was doing all the work — nothing recorded it.

Two stages happily break it. The scheduler may issue independent work in the gap, and the spiller may
then turn that work into a **reload**, which is a brand-new virtual register with no reason not to be
given `AX`. `LinearScanAllocator.InFlightByIndex` closes it: walking each block, it records the span
between where a physical register was last defined (a named write or a clobber) and where an
instruction reads it back, and any virtual interval overlapping that span may not use the register.
It is the mirror image of `PinnedByIndex` — that one protects a value *from* a pinned write, this one
protects the pinned write's value *until* it is read. The span is per block because this back end
never carries a physical value across a branch.

This is the fault [BACKENDS.md](BACKENDS.md) recorded as the array-slice aliasing bug, and it was not
about slices, descriptors or allocation order. A rank-2 subscript is a runtime product, so it goes
through `rt_lmul`; with the row term stored through whatever `AX` last held, every row wrote over the
first. `tests/optimize/CODEGEN.BAS` printed `twodim 0` for 6, and two array slices appeared to share
memory. `BackendArrayElementTests.Run_GivenARankTwoIntegerArrayWalkedByNestedCounters_…` is the
program, `LinearScanAllocatorTests.Allocate_GivenAValueCarriedInAxAcrossAnUnrelatedDefinition_…` the
mechanism.

### A 16-bit multiply is the accumulator form, not the 386's two-operand one

The selector mapped `mul i16` onto `IMUL r16, r/m16` — `0F AF`, an **80386** encoding. On the default
`$CPU 8086` target that is not an instruction, so a routed program that multiplied was relying on the
emulator being a 486. It now emits the accumulator form every 8086 has: the factor into a register
(there is no immediate form), `MOV AX,lhs`, `IMUL r16`, and the low half back out, with `AX` and `DX`
declared clobbers exactly as `SelectDivide` does for `IDIV`. That is the shape the direct emitter
writes, so the optimizer's `F7 /5` expectations mean the same thing on both paths.

The factor is deliberately **not** pinned to the `BX` the direct emitter always uses. Measured: `BX`
is one of only three registers that can address memory on this target, and reserving it across every
multiply left the spill loop with no way to place an address value — the allocator retried past any
useful bound and the suite stopped finishing. Matching the register exactly is not worth that.

On top of it, `InstructionSelector.TryDecomposeConstantMultiply` implements **O0078**:
`ConstantMultiplyPlan` compares binary and signed-digit Horner chains for every native modular
byte, word and LONG constant. `TargetCost.PreferConstantMultiplyChain` prices the actual instruction
count, including carry-linked word-pair operations, against the target multiply. The generator
supplies that model only under SPEED; a tie or loss retains the multiply. Repeated one-bit shifts
remain legal on the baseline 8086, and the checked/widened word and promoted x87 paths are unchanged.

### The 80186 shift-by-immediate was reachable from three other places - CLOSED

The care taken just above was local to the multiply decomposition, and the same encoding went out
unguarded elsewhere. `Assembler.Shift(op, Reg, int)` emits `D0`/`D1` for a count of one and `C0`/`C1`
otherwise, and `C0`/`C1` are **80186** instructions - so on the default `$CPU 8086` target three
selections produced code the declared part does not have:

| site | shape | count |
|---|---|---|
| `SelectBinary`, two-address arm | `SHIFT LEFT a%, 4` and every narrow shift by a literal | 2..31 |
| `TryGepOffset` | scaling a subscript by a power-of-two element size | `SHL r, 2` for a 4-byte element, `3` for an 8-byte one |
| `SelectCast` (`SExt` to a pair) | smearing the sign bit into the high word | `SAR hi, 15` |

**No oracle in this project can see it**, which is why it survived: `Cpu8086` implements `C0`/`C1`
(its own case is labelled "186 shift by immediate") and DOSBox emulates a 386, so every battery,
golden and differential run passes either way. Same class as the `0F AF` multiply above, and found the
same way - by reading the encoding rather than by running anything.

`InstructionSelector.SelectConstantShift` is now the one door for a constant count. Count one keeps
`D0`/`D1`; an 80186-or-later target keeps the compact immediate; otherwise a count up to four becomes
that many single-bit shifts and anything larger is staged into `CL`. That is the rule the direct
emitter states for itself - "1-shifts up to four, CL beyond - never the 186+ immediate form"
(`CodeGenerator.EmitShiftLeft`) - so the two paths now spell a narrow shift the same way.

**The sign smear deliberately does not go through it**, and that is the half the repair estimate was
about. Fifteen is the one count too large to unroll, so it would have taken the `CL` form and put a
`CX` clobber on every widening of an INTEGER to a LONG - one of the shapes the allocator meets most
often. `ADD r,r; SBB r,r` is the same four bytes, needs no register and runs on every part: the `ADD`
leaves the sign bit in `CF` and subtracting a register from itself is `-CF`. The two are joined by the
flags the scheduler already models, exactly as `SelectWideShift`'s `SHL`/`RCL` steps are.

Re-measured on 2026-08-27: production routes 263/263 functions optimized and 259/263 unoptimized, and
owns 161/161 module bodies. The optimized selector and allocator take 263/263 functions. The
execution differential is 317 participating / 317 agreeing /
0 emulator-limited / 0 disagreeing, and the spiller's worst case is 168 rounds optimized and 153
unoptimized - lower than the 174 recorded before, and nowhere near the budget.

The assertion is `BackendCpuTargetTests.Selection_GivenAn8086Target_ThenNoShiftCarriesAn80186ImmediateCount`,
and it is made against the **machine IR** rather than the image on purpose: `C1` is an ordinary byte
and a search of the executable matches a displacement, a literal or a string as readily as an opcode.

The inline-assembly path makes the same target distinction. Its policy expands a multi-bit immediate
shift into repeated 8086 count-one instructions; it refuses `PUSH` with an immediate or label offset
under `$CPU 8086`, because the text assembler would otherwise emit the 80186-only `6A`/`68` opcode.
Register and memory `PUSH` remain legal. The artifact writer returns no image after a routed emission
diagnostic, so callers cannot accidentally save a partial binary. `InlineAsm8086PushTests` checks the
refusal and both legal CPU/register cases; the dialect metastatement battery checks that the two shift
targets produce different images rather than incorrectly demanding rejection of a safely expanded shift.

The same gate refuses `PUSHA`/`POPA` below 80186 and distinguishes `IMUL` forms: word
register/immediate and three-operand forms require 80186, while word register/register or
register/memory without an immediate requires 80386. One-operand `IMUL` remains legal on 8086.
The 32-bit forms still use the GP32 emulator on an 8086 target. `InlineAsmCpuFloorTests` checks
these boundaries against the [Microsoft MASM 6.0 Programmer's Guide](https://msarchive.pcjs.org/mspl13/masm/mpguide/).

## `EXIT FAR`: PB's other non-local jump

The keyword argues for the wrong reading. `EXIT FAR` is not a far **return** and pops nothing: `EXIT
FAR AT label` records an unwind point — a target offset plus the `SP` and `BP` of the frame it belongs
to — and a bare `EXIT FAR` at any call depth afterwards puts that frame back and jumps there,
abandoning every procedure frame and `GOSUB` in between without unwinding them. The procedure that
fires it never returns to its caller, and neither does anything between it and the landing point.

So it is `ON ERROR` in a different suit, and it took the same treatment rather than a new one. Arming
is an **intrinsic the selector expands in place** (`rt_efar_arm`) for the reason arming a handler is:
it captures the *current* `SP` and `BP`, and a `CALL` would capture its own. The bare form
(`rt_efar_go`) is a call that never comes back, followed by `unreachable` — two `MOV`s out of the cells
and a `JMP` through the third, which is exactly what `CodeGenerator.Vendor.EmitExitFar` writes and into
the same three cells, so the two emitters can be mixed in one image. Both loads carry an explicit
clobber of what they write, which is what pins the sequence: the scheduler treats a clobber as a
barrier, so nothing addressed off `BP` can be moved after the `MOV` that replaces `BP`.

The function that **arms** is marked `HasErrorHandler`, taking it out of the optimizer whole. The
justification is unchanged from `ON ERROR`: the landing block is entered by an edge the CFG does not
have, so a reachability pass would delete it and `mem2reg` would promote variables the landing then
reads out of registers holding somebody else's value. The function that *fires* needs no mark — it
only leaves.

`EXIT FAR AT` can only name a label of its own procedure, and the front end already enforces that (a
reference elsewhere is `undefined label`), so the lowering's guard for it is defence rather than a
path. Nothing renders it back to BASIC and nothing emits it in C: the arm is a frame capture, and that
has no spelling in either.

`DIFF14.BAS` also has a `SUB Noisy(n%)` with a **BYREF** parameter, which `BackendProcs` excludes from
whole-procedure routing. Its caller can nevertheless route whenever register-parameter conversion is
inactive: unoptimized and non-SPEED optimized builds call the direct BASIC/PASCAL body through the
shared stack ABI. That restored the optimized half of this corpus program without pretending the
callee itself was eligible. What `EXIT FAR` does *through* the back end is
verified by `BackendExitFarTests`, which runs both emitters over programs shaped to route: an unwind
out of a loop, out of three nested
frames, out of a `FUNCTION` that had already assigned its result (the caller never receives it — an
unwind is not a return), and the same procedure returning normally on a call that does not fire one.

## An inline-asm block can say which registers it defines, and for how long

A clobber list says *nothing of yours survives this block*. What it does not say — and what the last
declining function in the corpus needed — is *something of mine must*. `LOWLEVEL.BAS` sets `CX` to 5,
runs `n = n + 1`, then decrements `CX` and loops: the allocator, told only that the block destroys
everything, was free to put the `n + 1` temporary **in** `CX`, and the countdown ran once. It printed
1 for 5, and the shape declined outright rather than being compiled to that.

The fix is the declaration the decline's own comment asked for, taken from the text rather than from
the programmer. `TextAssembler.Analyze` parses the statement with the tokenizer and operand parser
that also **emit** it — only the parser knows that `MOV AL, ES:[BX]` reads `BX`, writes half of `AX`
and touches no flags, and none of that is in the spelling of a name — and answers an
`AsmRegisterEffect`. The three register sets in it are approximated in different directions, which is
the whole of its correctness:

| set | direction | getting it wrong |
|---|---|---|
| `Reads` | may read | under-claiming loses a value the text needed |
| `Defines` | may write | under-claiming leaves a later read with no producer to protect |
| `Kills` | **must** write | over-claiming ends a promise an earlier statement is still keeping |

So a byte half (`MOV AL, …`) defines `AX` without killing it, and the `DX` of a one-operand `MUL` is
defined without being killed because only the sixteen-bit form writes it. `AH`, `AL` and `EAX` are all
`AX`: the resource being contended for is the word register the allocator hands out.

`LinearScanAllocator.AsmHeldByIndex` then reserves each register over exactly the stretch between the
statement that defines it and the one that reads it — the same `[producer + 1, reader − 1]` window
`InFlightByIndex` opens for a call result, refused to every interval that overlaps it. It has to be
its own analysis rather than a widening of that one, and the reason is the clobber list again: a
`CALL`'s clobbers really do destroy what they name, so `InFlight` may read a clobber as a kill, while
an asm block declares the whole file and writes almost none of it. Reading *its* clobbers as kills
would end a promise the text is still keeping.

### What it refuses, and the one thing it deliberately does not

- **A destroyer in the window declines.** A `CALL` or an ABI-pinned write between the producer and the
  reader is not a reservation problem — no allocation can answer it — so the function goes back to the
  direct emitter whole.
- **…unless the read was only inferred.** An `INT` is whatever its handler reads, and a `CALL` is
  whatever the callee does; both are opaque, and an opaque statement is modelled as reading *and*
  writing everything, which keeps a chain of producers and consumers unbroken across it. But a read
  arrived at that way is the absence of information rather than evidence, and declining on it would
  buy nothing: the direct emitter's own `PRINT` destroys the caller-saved file too. Such a read is cut
  at the destroyer and protected only from there on. Without that distinction `LOWLEVEL` declines
  anyway — its `INT &H10` would claim the `CX` of a loop that finished four `PRINT`s ago.
- **A write to `BP` or `SP` declines at selection.** Those are not values in the register file, they
  are the frame every local, spill slot and parameter is addressed through.
- **The flags are carried like a register** — `! DEC CX` then `! JNZ AddLoop` is the same promise —
  and something writing flags in between declines, since nothing can be allocated to them.
- **Segment registers are not carried at all.** Neither path promises one survives a BASIC statement:
  both reload `ES` immediately in front of a far access, which is where the value would go.

An unlisted mnemonic and a line that does not parse both come out opaque, which is why the table may
stay as short as the corpus needs. A family that is missing costs a decline, never a wrong answer.

Two supporting corrections came with it, and both are the same mistake in different places: **an asm
jump is an edge, and it leaves from its own instruction.** `!JNZ AddLoop` transfers control where no
graph here draws an edge, so `MBlock.SuccessorsWithAsmJumps` supplies it to liveness — a value live
round that loop used to die at its last *linear* use. Attaching it to the end of the block instead is
not merely imprecise: `AddLoop:` in `LOWLEVEL` stands in front of the whole rest of the program, so
the block is its own successor, `CX` came out live at every instruction after the loop as well, and
the first `PRINT` past it declined the function for destroying a register nothing wanted.

With this the SELECTOR's reach over the corpus is complete: 161/165 programs lowered, **263/263
functions selected**, **263/263 allocated**, **161/161 module bodies**, and both decline histograms
empty.

**That is not the same as coverage, and this paragraph used to say it was.** Those counts are taken
over every function the lowering produced; the production routing refuses a procedure on its SHAPE
before the selector is ever asked — a QUAD, BYTE, FIX, EXT or record value, an unsupported
BYREF pointee, a non-default calling convention, or error handling in the body — and a procedure it
skips was in neither half of the ratio. Measured through the code generator itself, the corpus routes
**263 of 263 functions** with the optimizer on, **259 of 263** with it off, and **161 of 161 module
bodies** (docs/BACKENDS.md, "1. Coverage"). Near numeric BYREF parameters account for 12 recently
routed procedures: the one-word pointer enters at the direct BASIC/PASCAL frame offset, and the IR
loads and stores through it. Dynamic-string `SWAP` then removes the last procedure-body lowering
decline by crossing the raw owner-cell handles without copying or freeing either one. Dynamic-string
procedure parameters and results add three more routed corpus functions: handles travel as one-word
arguments/results, while the IR releases BYVAL parameters, locals, copy-in temporaries and discarded
results at their ownership boundaries. The final optimized gap closed when a linked BASIC/PASCAL
external declaration stopped disqualifying its caller wholesale: the census builds the PBU named by
`$LINK`, and `LINKDEMO` routes through numeric, BYREF, nested and dynamic-string unit calls in both
optimizer modes. Near CDECL/STDCALL external calls route with their declared order and cleanup. Near
FASTCALL external calls route leading words; MSFASTCALL/BCFASTCALL route the vendors' typed classes;
WATCALL calls also route LONGs and far pointers through DX:AX/CX:BX, floats on the stack, and
restore right-to-left overflow in the caller. The four
unoptimized gaps that remained - two phi edge-copy cycles, one `FPToSI f80 -> i64`, one `f32` `select` -
have since closed, and closing them made the two figures the same one: all four were selection arms,
so what the optimizer had been supplying was the accident of folding those shapes away rather than any
coverage of its own. `ON n GOSUB`, the last construct the lowering had no arm for, closed with them, and
the corpus now routes **320 of 320 functions in both optimizer modes** over **169 of 169 module
bodies**. The selector figures are still worth having: they say the optimized selector refuses nothing
the filter offers it, which makes the filter the frontier rather than a
symptom. `LOWLEVEL.BAS`
prints 5 through the routed path and matches its golden output line for line
(`BackendInlineAsmTests.InlineAsm_GivenLowLevelBas_…`), and the test that used to record the defect now
asserts the two paths agree for the better reason — the routed side really compiles the body.

## Register residency: keeping a loop's counter and accumulator in registers

pb36's O5 promises a hot loop counter in `SI` and a second hot local in `DI`, and a routed function got
neither. Making the residency real took three pieces, and only the last is the preference the missing
item was described as.

**A loop-carried value was not even in a register.** Linear scan asks "does a `CALL` destroy a register
anywhere this value is live" and answered it from the live INTERVAL, which is the hull of the value's
live points over the laid-out instruction order. `IrLowering` emits a `FOR` as head / exit / body /
latch, so the block holding the `PRINT` that follows the loop sits *inside* the hull of every value the
loop carries - and that block calls the runtime, which clobbers everything. The counter was therefore
spilled to a frame cell in every counted loop with a `PRINT` after it, which is most of them.
`LivenessAnalysis.Analyze` now keeps the per-instruction marks the hull is made of, and the clobber
question is asked of those. That is sound for that question and only that one: a value dead at `i` has
no path from `i` to a use without an intervening definition, so nothing that instruction destroys is
ever read back - while the hull still governs which values may share a register.

**The register was copied in and out on every iteration.** Out-of-SSA gives a phi one virtual register
for the value entering the loop and another for the value computed in the body, and a two-address
machine adds a second copy in front of the increment, so `FOR i` came out as
`MOV t, i / ADD t, 1 / MOV i, t` over two registers. No preference fixes that - the two ranges really
do overlap. `Backend/CopyCoalescer.cs` merges them, on the standard rule: two values may share a
register unless a DEFINITION of one lands where the other is still live, the copies between them
excepted. An earlier version proved the weaker "equal wherever both are live" by forward dataflow and
**miscompiled** - `MOV a, b / MOV b, c / use a` has the two provably equal at the second instruction,
and merging makes that instruction destroy what the third one reads. The property has to be about
definitions, not about points.

**Then the preference.** `SI` and `DI` are not faster; they are the two that no fixed-register sequence
claims - a multiply or divide owns `AX`/`DX`, a shift owns `CL`, a dispatch works in `AX`/`BX`/`CX`, and
every runtime entry names its argument registers. A value the whole loop reads is the one most likely
to be standing in one of those spots when the body needs it. `LivenessAnalysis.LoopCarried` names the
values whose range covers a back edge, and the sweep offers them `SI`/`DI` first.

All three ride on `$OPTIMIZE SPEED`, and none of them may cost an allocation - the rule this back end
has already been bitten by once, when reserving one addressing register across every multiply left the
spiller unable to place an address value. Coalescing unions two live ranges, so the merged value must
dodge the clobbers of both; the preference asks for two of the three registers that can address memory.
So the speed policy runs on a **copy** of the function and commits only if it allocates, and the plain
policy then runs on the untouched original. `BackendResidencyTests` measures the consequence over every
corpus function rather than trusting the argument: nothing that allocates under the baseline target
declines under the speed one.

**The 386 extension keeps only proven recurrences whole.** Under an optimized `$CPU 80386` SPEED
target, a loop-carried LONG phi whose complete incoming expression is constants and supported dword
arithmetic uses one virtual dword and is offered `ESI`/`EDI`. The eligibility set is reduced to a
fixed point: a load, argument, runtime result, cast or unsupported operation on any incoming edge
keeps the recurrence on the established word-pair representation. Calls still use the 16-bit ABI;
the selector stages a native dword to a frame cell when it must supply the low/high words. This closes
the `Emit_GivenLongForLoop`, `Emit_GivenLongAccumulatorLoop` and 386 constant-limit cases without
making baseline allocation depend on paired physical registers.

**Canonical pre-tested loops rotate after out-of-SSA.** `MachineLoopRotation` recognizes only a
three-instruction `CMP/Jcc/Jmp` header with one preheader, one latch and exactly one arm that reaches
that latch. It keeps the header as the zero-trip guard, replaces the latch's jump back to it with a
copy of the guard, and sends the continuing edge directly to the body. Running after phi edge copies
is the key: the latch has already installed the next value in the phi register, so the copied compare
tests exactly what the next header visit would have tested. Computed guards and multi-backedge loops
do not match. The transform is SPEED-only and closes both routed `DO WHILE` and register-counter `FOR`
rotation shapes.

What this does NOT reach, measured with pb36 routed by default:

| still missing | why |
|---|---|
| a counter resident across every `PRINT` form in the loop body | runtime inspection and tests now prove `rt_print_i16`, `rt_print_i32` and newline preserve `SI`/`DI`, which closes the count-only and two-accumulator cases and lets native LONG values survive numeric output. String-variable output, comma zones and file selection retain the conservative full clobber set; the remaining numeric-print shape fixture also needs separate instruction-shape parity |
| whether the counter takes `SI` and the accumulator `DI` or the reverse | the direct emitter has two conventions - a `FOR` counter is its `SI` resident, while a `DO` loop's FIRST hot local is - and `Emit_GivenConditionalAccumulateLoop` and `Emit_GivenDoLoopAccumulator` therefore assert opposite assignments for two loops the machine IR cannot tell apart. Measured both ways round: the order of `_resident` moves which of the two passes, and nothing else |
| two fixtures that measure no loop at all | `Emit_GivenAccumulatorLoop` and `Emit_GivenNestedIntegerLoops` are constant-folded to `PRINT 55` and `PRINT 288` by the IR pipeline in BOTH of their builds, so there is no loop left for residency to shrink - the same "measures an empty `main`" family docs/BACKENDS.md records |

## `FISTP` does not truncate, and routed `FIX` therefore did not either

The selector took `SIToFP(FPToSI(x, i64), f)` — the pair `IrLowering` emits for `FIX` and, with a
correction behind it, for `INT` — down a qword round trip: `FLD x; FISTP qword [cell];
FILD qword [cell]; FSTP result`. Its own comment called that "truncation toward zero at 64-bit
precision". It is not. **`FISTP` rounds by the x87 control word**, and nothing had touched that
word, so it rounded to nearest with ties to even: routed `FIX(-1.5)` answered `-2`, and PB's answer
is `-1`.

The IR meant truncation and every other consumer of `FPToSI` reads it that way — `IrConstFold` folds
it with a C cast, `CEmitter` writes one, `LlvmEmitter` writes `fptosi`. So this was a **selection**
bug, not a lowering one, and neither `--emit-c` nor `--emit-llvm` was ever wrong.

Nothing in the corpus could see it. Every `FIX` there has a constant argument, which the folder
answers long before selection is reached, so the emitted image contains no conversion at all. The
regression test therefore takes its subject from a `NOINLINE` function called from **five sites with
five different values**, the smallest shape neither the folder nor IPCP can collapse, and it **runs**
both images and diffs them rather than asserting on bytes — a byte assertion is exactly what let a
plausible-looking sequence sit there.

`FIX` now goes through **`rt_trunc`**, the routine the direct emitter's `FIX` already calls:
`FRNDINT` under RC=11 with the caller's control word restored afterwards. A control-word bracket
selected inline would have needed two new `MOpcode`s (the machine IR has no `FLDCW`/`FNSTCW` at all,
so it cannot express a rounding mode today) and would have been just as correct on the values a
qword holds — but the two paths emit into the **same image**, and one program must not truncate two
ways. That is the argument `MathSequence` already makes about `SIN` under `$CPU 386`. Sharing the
routine settles the magnitudes as well: `FRNDINT` answers `FIX(1E30)` with `1E30`, where any
`FISTP`-based sequence stores the integer-indefinite value.

The three roundings stay observably distinct, which is the point of the fix, and each value pins it:

| | `-1.5` | `-2.5` | `1.5` | `2.5` | `-1.2` |
|---|---|---|---|---|---|
| `FIX` — toward zero, `rt_trunc` | -1 | -2 | 1 | 2 | -1 |
| `INT` — floor, `rt_trunc` then `-1` when `x < trunc(x)` | -2 | -3 | 1 | 2 | -2 |
| `CINT` — nearest, ties to even, `FISTP` | -2 | -2 | 2 | 2 | -1 |

`INT` needed no change: its correction yields the floor under *any* rounding the round trip performs,
which is why it was right while `FIX` was wrong. `CINT` is a different opcode — `FPToSIRound`, taken
by `SelectFloatToInt` — and it wants precisely the nearest-with-ties-to-even that `FISTP` gives, so
it is the one conversion here still allowed to store through one.


### Graphics fidelity contract (S1)

For VGA-compatible adapters, the physical graphics surface is selected by the
current BIOS video mode, not by the dimensions of the last accelerated path.

| BASIC SCREEN | BIOS mode | Width | Height |
| --- | --- | ---: | ---: |
| 1 | 04h | 320 | 200 |
| 2 | 06h | 640 | 200 |
| 7 | 0Dh | 320 | 200 |
| 8 | 0Eh | 640 | 200 |
| 9 | 10h | 640 | 350 |
| 11 | 11h | 640 | 480 |
| 12 | 12h | 640 | 480 |
| 13 | 13h | 320 | 200 |

- **Must:** Given a four-plane VGA mode (7, 8, 9 or 12), when GET captures
  a rectangle and PUT consumes it, preserve the existing mode-12 image
  contract (pixel width, pixel height, four low-to-high plane streams per
  scanline, MSB first, zero-filled word-aligned plane rows). All five verbs
  operate on the four-bit palette index. Reject rectangles outside the
  physical surface with Error 5 before transferring pixels.
- **Must:** For single-plane SCREEN 1, 2, 11 and 13, store width in bits,
  height in pixels and byte-rounded rows of respectively 2, 1, 1 and 8 bits
  per pixel, most significant pixel first, unused low bits zero. Preserve
  SCREEN 13's existing byte layout. PUT applies its logical operation within
  the mode's color mask. Reject invalid rectangles, zero dimensions and
  widths not divisible by the mode's bits per pixel with Error 5 before
  transferring pixels. The same rectangle validation applies to four-plane
  images. The single-plane format follows the GW-BASIC size formula; original
  compiler byte vectors for CGA/monochrome remain to be captured.
- **Must:** GET and PUT check the remaining numeric array capacity from
  the selected element (or whole-array origin), including the four-byte
  header, all padded rows and planes, before transferring any pixels or
  header bytes. Reject insufficient storage or a 64 KiB segment crossing
  with Error 5. Array subscripts are evaluated once and bounds-checked.
- **Must:** Given a supported graphics mode, when solid PAINT reaches the
  physical edge, terminate the scan there, not at a fixed mode-13 boundary.
  Existing mode-12 and mode-13 acceleration remains restricted to its
  certified hardware configuration.
- **Must:** Given physical screen coordinates outside the graphics surface,
  PSET/PRESET and the pixel-based drawing fallbacks do not write a pixel;
  POINT returns -1. A direct SCREEN-13 IR load or store requires proof that
  both coordinates are in range, not just proof of the video mode. In-range
  operations retain the existing optimized paths.
- **Must:** `VIEW (x1,y1)-(x2,y2)` clips all pixel drawing and reads to the
  inclusive rectangle and uses its upper-left corner as the coordinate origin.
  `VIEW SCREEN` clips to the same rectangle but retains absolute coordinates.
  Normalize either ordering of rectangle corners. The rectangle must be wholly
  on screen and supplied fill/border attributes valid for the mode; otherwise
  raise Error 5 without changing the existing viewport. `VIEW` without arguments and `SCREEN`
  reset the viewport. Optional fill and border colors draw the interior and a
  one-pixel exterior outline respectively, clipped to the physical screen.
  GET/PUT must fit entirely inside the viewport; PAINT must not cross its edges.
  Disable direct packed/planar raster specialization while a viewport is active.
- **Must:** On a 256 KiB VGA adapter, SCREEN 7, 8 and 9 expose 8, 4 and 2
  graphics pages respectively; the other supported graphics modes expose
  only page zero. The active page selects pixel reads and writes, including
  GET/PUT, LINE and PAINT; the visual page selects the BIOS display page
  independently. Changing pages in the same mode preserves pixels. An
  omitted page retains its selection; an actual mode change resets both
  to zero. Reject a supplied page outside the supported range with Error 5.
  When a supported mode and explicit pages are supplied together, validate both
  pages against the requested mode before changing mode, page or viewport.
  Invalid page arguments preserve the previous framebuffer and selections.
- **Must:** In dialects supporting PCOPY, copy an entire graphics page to
  another valid page independently of the active/visual page and viewport.
  Preserve both selections and reject invalid page indices with Error 5.
- **Must:** CLS 1 clears the active graphics viewport (the whole graphics
  page if no viewport is defined); CLS 0 clears the entire active page
  while preserving viewport geometry. Argumentless CLS prefers the active
  graphics viewport, then the configured text viewport, then the whole
  page. Preserve the separate visual page.
- **Must:** Numeric PAINT accepts only palette attributes available in the
  supported mode; invalid fill or border values raise Error 5 before painting.
  An off-viewport seed remains a no-op.
- **Must:** For a string PAINT tile, repeat rows aligned to physical screen
  coordinates. SCREEN 1 has four two-bit pixels per byte; SCREEN 2/11 eight
  one-bit pixels; SCREEN 7/8/9/12 eight pixels in four low-to-high plane
  bytes per row; SCREEN 13 one eight-bit pixel per byte. Require 1–64
  complete rows, and a one-byte explicit background. Reject invalid lengths
  and three consecutive complete rows matching the background byte with
  Error 5. Use foreground as the default border for a tile. A separate
  temporary visited bitmap prevents repeated traversal of already processed
  pixels. A complete horizontal span already matching its tile row stops
  propagation into adjacent spans, unless the complete tile row equals the
  configured background slice (default zero). Partially matching spans still
  fill and propagate. Respect border color, active page and viewport. Release
  temporary DOS memory and strings before raising an error. Exact traversal
  order for irregular pre-existing patterns still needs an original-compiler oracle.
- **Must:** WINDOW maps finite, nondegenerate real coordinate rectangles to
  the inclusive pixel extent of the current viewport. Normalize either
  ordering of corners. Normal WINDOW maps increasing y upward; WINDOW
  SCREEN maps increasing y downward. WINDOW alone restores pixel
  coordinates. Map source points before rounding/rasterization for PSET,
  PRESET, LINE, POINT(x,y), PAINT, GET/PUT and CIRCLE centres/radii.
  Reject a degenerate window with Error 5 without replacing the prior
  mapping. Preserve the existing direct-pixel optimization in modules
  that never declare WINDOW. In Cartesian mode PUT's position denotes
  the lower-left image corner.
- **Must:** PMAP(value,0/1) maps logical x/y to rounded viewport pixel
  coordinates using the same transform as raster statements. PMAP(value,2/3)
  performs the inverse transform with a real result. Without WINDOW the
  transform is the identity (forward selectors round to pixels). POINT(0/1)
  returns the graphics cursor in viewport pixel coordinates; POINT(2/3)
  returns its corresponding logical coordinate. Invalid selectors raise Error 5.
  Queries do not change the graphics cursor. A one-pixel viewport axis maps
  its only pixel to the logical origin rather than dividing by zero.
- **Must:** Console PRINT, LOCATE, CSRLIN and text-mode SCREEN(row,column)
  address the selected active page, independently of the visible page.
  File/redirection output retains the ordinary DOS handle path. VIEW PRINT
  (or VIEW TEXT where supported) sets an inclusive scrolling row range;
  invalid rows raise Error 5 without replacing it. CLS 2 clears just that
  range, or all but the last text row by default. CLS 0 clears the whole
  page. Ordinary printing outside the text viewport remains permitted.
  Explicit-page glyph writes use BIOS page addressing; scrolling temporarily
  selects the active page and restores the previous visible page.
- **Must:** In SCREEN 0, COLOR foreground (0–31, including blink) and
  background (0–7) determine the attribute of subsequent console glyphs
  and blanks written by CLS or scrolling. Omitted fields retain their value;
  invalid supplied fields raise Error 5 without changing the attribute.
  The active page selects the destination, not the visible page. Existing
  glyphs retain their attributes until overwritten, and redirected/file
  PRINT continues to write bytes. An actual mode change restores the default
  text attribute. Border and graphics palette handling remain separate.
  See the QuickBASIC Language Reference and Microsoft KB29943.
- **Must:** Given a CIRCLE arc with explicit nonnegative start and end angles
  within a full turn, when the end precedes the start, continue through angle
  zero to the end counterclockwise. Include both endpoints, retain the center
  as the graphics cursor, and clip using the ordinary pixel path. This follows
  the circular angle domain of the Microsoft QuickBASIC 4.5 Language Reference.
- **Must:** A negative explicit CIRCLE start or end angle requests a solid
  radius from the center to the corresponding arc endpoint. Use its absolute
  magnitude for the angle itself, and do not draw a radius for a positive
  endpoint or signed zero. Both radii obey the same clipping and aspect
  rules as the arc; leave the cursor at the center.
- **Must:** PSET, PRESET, LINE, CIRCLE, GET, PUT and PAINT accept STEP
  before a coordinate pair. Offsets are relative to the prior graphics cursor
  in the current coordinate system, except that a second LINE or GET pair
  with STEP is relative to the first pair. Evaluate each offset once and map
  logical coordinates before rasterization. Preserve STEP in source emission.
- **Must:** With WINDOW active, DRAW moves the physical cursor without changing
  the logical cursor reported by POINT(2/3). Consecutive DRAW statements keep
  that logical reference until an ordinary graphics statement or a new
  coordinate system replaces it. An omitted LINE start or STEP after DRAW
  uses that logical reference, as documented in [Microsoft KB44352](https://www.betaarchive.com/wiki/index.php/Microsoft_KB_Archive/44352).
- **Must:** In QuickBASIC 4.0/4.5, QBasic and BASIC PDS, an omitted CIRCLE
  aspect uses the active graphics mode's physical resolution: y-radius/x-radius
  = 4 * height / (3 * width), as specified by the QuickBASIC Language Reference.
  Explicit aspects take precedence. Preserve the existing Borland-family
  pixel-circle behavior until its original-compiler defaults are verified.
- **Must:** CIRCLE rejects a negative raster radius, an unsupported graphics
  mode, or an out-of-range palette attribute with Error 5 before drawing.
  The arc form also rejects nonfinite angles, angles outside one signed
  revolution (allow the documented single-precision approximation of 2*pi),
  and nonpositive or nonfinite aspect ratios. An invalid invocation leaves
  the raster cursor, saved logical WINDOW cursor after DRAW, and framebuffer
  unchanged and does not leave x87 operands on the stack. Only a validated
  CIRCLE consumes the saved logical cursor. Preserve the existing zero-radius behavior.
- **Should:** Implement remaining CIRCLE/WINDOW aspect and DRAW/STEP window semantics,
  exact historical text key-line and border/palette behavior and remaining
  historical error behavior.
- **Could:** Extend direct-memory acceleration to additional modes after
  independent hardware and original-compiler comparisons.
- **Won't:** Introduce new dependencies or change the proven mode-12 image
  representation as part of extending its fallback to other four-plane modes.

Reference material: [Microsoft QuickBASIC 4.5 Language Reference](https://www.pcjs.org/documents/books/mspl13/basic/qblang/)
(GET/PUT, SCREEN, VIEW, VIEW PRINT, PAINT, WINDOW, PMAP and POINT) and [Microsoft KB51412](https://legacyupdate.net/kb/article/51412/how-basics-graphics-get-statement-stores-graphics-in-an-array)
(four-plane data layout); use the documented mode geometry and
logical operations as behavioral reference, not as implementation code.
The precise existing word-padded image layout is a repository compatibility
contract; original-compiler byte-for-byte comparison in additional modes
remains necessary. The VGA 16-color assumption for SCREEN 9 does not
establish support for reduced-memory EGA configurations.
