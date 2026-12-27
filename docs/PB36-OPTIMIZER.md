# PB 3.6 optimizer — coverage, pillars, roadmap and verification

The optimizer is not part of the pb36 language: every pass is reachable from any dialect with
`--optimize`, and `pb36` only turns it on by default. The language is described in
[PB36-LANGUAGE.md](PB36-LANGUAGE.md), the per-pass catalogue lives in
[optimizations/](optimizations/README.md), and [PB36.md](PB36.md) is the overview.

Requirements in this file use MoSCoW; each item names its verification gate.

## Optimization coverage

The optimizer is **not** a pb3.6 feature — only the *syntax* in this document is
dialect-gated. Every pass is reachable from any dialect with `--optimize`
(`pb36` merely defaults it on), so the pass catalog lives with the compiler
rather than with the language:

> **[docs/optimizations/](optimizations/README.md)** — one page per
> optimization, with zero-padded IDs (`O0001`…, `P0001`…, `R0001`…, `C0001`…),
> the sample source, the code emitted with and without the optimizer, the
> equivalent BASIC, and the implemented/planned status of each.

Two verification notes that belong to this document rather than to that index:

- **R1/R2 are verified by the screen-capture oracle** (2026-07): a compiled
  BASIC helper PEEKs B800 text memory into SCREEN.TXT after an unredirected run,
  so the observable screen is compared across build variants. `$OPTION VIDEO`
  direct B800 console PRINT keeps the exact DOS path for control chars, wraps and
  files — captures are screen-identical either way. The mode-13h pixel
  primitives are direct `A000:y*320+x` accesses (no BIOS per-pixel path exists at
  all), verified by pixel readback through POINT.
- **R4's SIMD and `CMOVcc` encodings are verified by assembler unit tests**, not
  by execution: DOSBox runs neither SSE/AVX nor CMOV. The MMX path *is*
  execution-verified.

### MMX / SSE2 / AVX / AVX-512 SIMD intrinsics (inline asm)

The assembler and inline-asm parser support the **MMX** (Pentium MMX, 64-bit `MM0..MM7`),
**SSE2** (128-bit `XMM0..XMM7`), **AVX** (256-bit `YMM0..YMM7`, VEX-encoded) and **AVX-512**
(512-bit `ZMM0..ZMM7`, EVEX-encoded) integer-SIMD instruction sets, so a program can hand-vectorise
with `!` statements: `MOVD`/`MOVQ`, `MOVDQA`/`MOVDQU` and the VEX/EVEX `VMOVDQA`/`VMOVDQU` (load/store
between an MMX/XMM/YMM/ZMM register, a GP register, or memory), packed `PADDB/W/D`(`/Q`) ·
`PSUBB/W/D`(`/Q`) (and saturating `PADDSW`/`PADDUSW`/`PSUBSW`/`PSUBUSW`), `PMULLW`/`PMULHW`,
`PAND`/`PANDN`/`POR`/`PXOR`, the packed compares `PCMPEQB/W/D` and `PCMPGTB/W/D`, the shifts
`PSLLW/D/Q` · `PSRLW/D/Q` · `PSRAW/D` (by a register or an immediate count), the pack/unpack family,
and `EMMS`.

- The **same MMX/SSE2 mnemonic** assembles to the MMX form for an `MM` operand or the 66-prefixed
  SSE2 form for an `XMM` operand — `! PADDW MM0, MM1` vs `! PADDW XMM0, XMM1`.
- The **AVX / AVX-512** forms are the three-operand `V`-mnemonics (`! VPADDW YMM0, YMM1, YMM2`),
  encoded with the 2-byte **VEX** (`C5`) prefix for `XMM`/`YMM` (128/256-bit) or the 4-byte **EVEX**
  (`62`) prefix for `ZMM` (512-bit) — selected automatically by the operand register class.

So the inline assembler scales 4 → 8 → 16 → 32 lanes by register choice (`MM` → `XMM` → `YMM` → `ZMM`).
Only MMX executes under DOSBox; the XMM/YMM/ZMM encodings are verified by assembler unit tests against
hand-computed VEX/EVEX opcodes, and the MMX path is execution-verified.

```basic
DIM a AS DWORD, b AS DWORD, c AS DWORD   ' two packed 16-bit lanes each
a = 1 + 2 * 65536 : b = 10 + 20 * 65536
! MOVD MM0, a
! MOVD MM1, b
! PADDW MM0, MM1                          ; lanes: 1+10, 2+20
! MOVD c, MM0
! EMMS                                    ; release the MMX/x87 state before any float use
' c now holds 11 and 22 in its two words
```

A variable named in an inline-asm body is treated as live by the optimizer (its data
slot and stores survive), so MMX intrinsics work with the optimizer on. MMX executes
under DOSBox, so these are verified by execution + assembler encoding unit tests (genuine
PBC 3.50 has no MMX, so it is not a differential oracle).

### `$CPU` feature flags

`$CPU 80586 [MMX] [SSE] [AVX] [AVX512] [AES]` declares the target microarchitecture floor
(`Cpu586`) and the SIMD extensions the program may assume. The optimizer's auto-vectoriser
emits the widest width the requested feature set allows and falls back to a narrower one (or
scalar) otherwise. The flags are off by default, so no existing program emits SIMD; genuine
PBC 3.50 predates `$CPU 80586`, so a program using it is verified by execution, not the oracle.

### Auto-vectorisation (R4)

Under `$OPTIMIZE SPEED` with `$CPU 80586 MMX`, a constant-trip loop of the shape

```basic
FOR i = lo TO hi : c(i) = a(i) OP b(i) : NEXT     ' OP is + - AND OR XOR *
```

over rank-1 static **2-byte-element** arrays is **auto-vectorised**, processing as many lanes per
iteration as the **cost-selected legal vector register** allows (O0147) — bounded by the `$CPU 80586` feature:

| feature | register | width | lanes | encoding |
| --- | --- | --- | --- | --- |
| `MMX` | `MM0` | 64-bit | 4 | legacy `0F` (+`EMMS`) |
| `SSE2` | `XMM0` | 128-bit | 8 | `66 0F` |
| `AVX2` | `YMM0` | 256-bit | 16 | 2-byte VEX `C5` |
| `AVX512BW` | `ZMM0` | 512-bit | 32 | 4-byte EVEX `62` |

The recogniser is `Ir/Passes/PackedLoopVectorization.cs`, run on the optimized SSA of the native
DOS build: a counted loop whose header holds only the counter and its constant limit, and whose body
loads twice, applies OP and stores once to near arrays stepping two bytes per iteration, becomes one
call to a packed kernel (`rt_packed16_add`, `_sub`, `_and`, `_or`, `_xor`, `_mul`). The DOS runtime
emits the kernel for the chosen width (AVX512F alone caps word arithmetic at AVX2): `load a[i..]` · `vec = a OP b[i..]` · `store c[i..]` over
three pointers stepping by the vector width - MMX/SSE2 with the 2-operand `Pxxx`, AVX/AVX-512 with the
3-operand `VPxxx` - then a masked word vector on AVX-512BW or a scalar loop otherwise over the last
`n MOD lanes` elements, or an overlapping final vector for proven disjoint ranges
([O0255](optimizations/O0255-overlapping-vector-tail.md)), and `EMMS` after MMX. AVX-512F alone uses
AVX2 for packed words. A
counter read after the loop gets its `FOR` end value. Each operation is **wrap-correct per 16-bit
lane** (`PADDW`/`PSUBW`/`PAND`/`POR`/`PXOR`/`PMULLW` all wrap mod 2¹⁶ exactly as the scalar
`INTEGER`/`WORD` ALU would), so the result is **byte-identical** to the scalar loop. The MMX path is
covered by DOSBox execution tests for every OP (`AutoVectorizeTests`,
`O0255OverlappingVectorTailTests`); the
XMM/YMM/ZMM paths are encoding-verified (DOSBox runs no SSE2/AVX). Loops with fewer than 8 trips, or
fewer than one whole vector, stay scalar, as does any body with a call, a second store or a branch.

**O0308 checked preflight.** Under `$ERROR OVERFLOW` an add or subtract carries a signed-overflow test
that raises Error 6, which a packed unit cannot do per lane. The loop is kept and put behind
`rt_packed16_add_checked` / `_sub_checked`: one read-only scan with the scalar instruction and `JO`;
no overflow, and the kernel computes the elements packed and the loop is skipped; an overflow, and
nothing is written and the original checked loop runs and raises at the element it always did. The
scan is a second walk over the arrays, so it is only taken for at least 32 elements and two whole
vectors. Bounds and counter checks the range analysis proves unnecessary are removed first, so a
loop with in-range subscripts vectorizes under `$ERROR BOUNDS` too; one it cannot prove keeps its
checks and stays scalar.

**O0074 wider shapes.** The same native pass also recognizes byte and dword
integer elementwise operations, invariant word broadcasts, associative word
reductions, signed-word min/max selections and guarded runtime-bound
loops. See [O0074](optimizations/O0074-wider-vectorization.md) for precise
legality rules and verification limits.

## The optimizer is dialect-agnostic

The optimizer is *orthogonal* to the dialect: pb36's new **language** (see
[PB36-LANGUAGE.md](PB36-LANGUAGE.md)) and the **optimizer** are independent axes that merely happen to ship
together. The optimizer lives between the binder and the x86-16 back end,
operating on the typed SSA IR `IrLowering` builds from the bound `SemanticModel`
every dialect produces, and that lowering carries the *per-dialect* types, wrap
rules and semantics. So it preserves observable behavior for every dialect, not just PB. The master gate
is `CodeGenerator.Optimize` (a settable property the driver wires to `--optimize`;
it merely *defaults on* for pb36 — `model.Dialect == Dialect.Pb36`), and
`--no-optimize` is the pb35-faithful escape hatch. Even the *lean-output* features
(P1 runtime trimming, P3 BSS, P5 COM output) and float demotion are gated on
`Optimize`, not the dialect, so a QB or TB program compiled with `--optimize` also
shrinks to a trimmed image - we have full control over the executable layout and
type (EXE/COM) for any dialect. Verified: with the optimizer forced on for *every*
dialect, all differential batteries (QB 1.0-4.5, PDS 7.0/7.1, TB 1.0/1.1, PB
2.x/3.0/3.5) stay byte-identical to their genuine compilers - the complete chain
(expression folding, SSA/SCCP/DSE, strength reduction, register allocation, float
demotion, lean output) is dialect-agnostic. So pb36 is **not** "the optimizing
dialect": optimization is available to all dialects; pb36 is the dialect that adds
the new *language*, with optimization simply preset on.
## Optimizer soundness for new expression nodes

Adding an expression node (the ternary `IF()`, and the operators/initializers to
come) is only sound if every optimizer pass that reasons about reads, escapes or
purity accounts for the node's children. Rather than touch ~13 walkers per node,
there is one registration point — `AstQuery.Subexpressions(expr)` lists a node's
immediate child expressions — and the conservative passes fall back to it for any
node they do not model explicitly: `SsaForm` escapes every contained variable
(excluding the node from SSA/SCCP/dead-store), float demotion blocks contained
candidates, IPCP assumes a contained write, and the DEF SEG pruner treats a
contained PEEK as observing the segment. So a new expression node is sound by
default (merely unoptimized inside); each new node need only be added to
`Subexpressions`, bound, and emitted.

Beyond sound-by-default, the optimizer now actively optimizes the new constructs:

- **Shift/rotate operators** are pure integral `BinaryExpr`s, so they are already
  SSA-tracked; they are now recognized as pure by CSE (`IsPure`) and as
  value-exact by float demotion (`TreeIsValueExact`), so they participate in
  common-subexpression elimination and never block de-floating. `ConstantFolder`
  folds shift-*left* (`<<`) at compile time (it is width/sign-independent;
  the emitter wraps to the bound type). Shift-*right* and rotates stay runtime —
  their result depends on the operand width and signedness, which the type-less
  folder does not know, so folding them would risk a wrong value.
- **The ternary `IfExpr`** is now tracked through the whole SSA pipeline rather
  than excluded: `SsaForm` (escape analysis + `RecordUses`), `Sccp`
  (`TrackedReads`/`Substitute`) and `DeadStore` (seeded from `UseVersions`) all
  recurse its condition and both branches. This matters because escaping is a
  *global* property — without this, a single ternary use would disable SSA/SCCP
  for that variable everywhere, not just in the ternary. The emitter already
  folds proven-constant reads inside the ternary (each branch emits through
  `EmitExpression` → `TryEmitProvenConstant`), and a constant-condition ternary
  folds to its taken branch at compile time (`ConstantFolder` + the
  `TryEmitFolded` path), with the untaken branch never evaluated.
- **CSE/folding correctness** is gated the same way as the existing ops: shifts
  are pure and never trap, and the constant-condition ternary fold only takes the
  selected branch (preserving short-circuit and never evaluating a side-effecting
  untaken branch). Verified by `Pb36LanguageFeatureTests` running under the
  optimizer (on by default for pb36): constant folds, SSA-through-ternary
  consistency with dead-store, and a non-constant-param ternary whose store must
  survive.

## Implementation status (— first wave landed)

This section records where each optimization was *first* implemented. The first
wave was written in the syntax-level emitter and its AST optimizer, both since
retired (`docs/DIRECT-EMITTER-RETIREMENT.md`): the `CodeGen/Opt*` passes other than
`OptPruner`/`OptPureFold`, the former `CodeGen/Ssa` mid-end (now SSA construction in
`Ir/Passes/Mem2Reg.cs` and SCCP in `Ir/Passes/Sccp.cs`), the interval lattice (now
`Ir/Analysis/IrRangeAnalysis.cs`) and the `Emit*` / `TryEmit*` statement routines named
below no longer exist. Every program now
compiles through the IR middle end and the x86-16 back end (`docs/PIPELINE.md`),
and each optimization's page in [docs/optimizations/](optimizations/README.md)
names its current implementation.

`--dialect pb36` exists and emits optimized code today:

- **P1 Runtime trimming** — implemented (`CodeGen/RuntimeTrimmer.cs`): a
  one-time probe emission maps every runtime label to its providing section
  and every section to its referenced labels; a reachability closure from the
  labels the user program references selects the minimal section set, emitted
  AFTER the user code (`DosRuntime.BindDeferred` pre-binds the label surface).
  The probe derives from the genuine emission, so the graph cannot drift.
- **P2 partially** — section-granular data (string console cells split from
  the 2 KiB descriptor table; per-subsystem data sections).
- **P4 heap demand** — unused string/array heap segments are not reserved
  (MZ MinAlloc): hello world drops from ~192 KiB resident to the single
  64 KiB main segment.
- **O1 constant folding** — pure integral expressions fold at the emitter,
  wrapped to the bound type (`CodeGenerator.WrapToType`), bit-equal to the
  runtime ALU result.
- **O4 subset** — `x * 2^n` (and `* 0` / `* 1`) lower to 8086-safe shifts
  with operand side effects preserved. Under `$ERROR OVERFLOW ON` the
  strength reducer backs off (a shift chain cannot raise the genuine `IMUL`'s
  error 6) so the checked multiply keeps its real instruction and `JNO` guard
  - oracle battery `tests/diff/DIFF41.BAS`. In the modular int16 path
  (`v% * c`) `$OPTIMIZE SPEED` widens the reduction past powers of two:
  two-bit multipliers `2^a+2^b` lower to `(v + v<<(a-b))<<b`, contiguous-run
  multipliers `2^a-2^b` to `(v<<(a-b) - v)<<b`, negatives via a trailing
  `NEG`, three-term multipliers keeping the compact `IMUL` - sound because the
  modular path only runs unchecked, so every chain reproduces the product's
  low 16 bits exactly (oracle battery `tests/diff/DIFF42.BAS`).
- **P7 trivial-I/O lowering** — planned. The earlier implementation inspected
  optimized IR and returned hand-authored x86 bytes directly from artifact
  construction. It was retired because the selected and allocated machine body
  was never emitted. A replacement must express the fold in IR or Machine IR so
  Low IR verification, selection, scheduling, allocation and
  `X86ProductionEmitter` remain mandatory.
- **P5 automatic `.COM`** — implemented (`CodeGenerator.Container`): an
  optimized, self-contained program (no `$LINK`, not a unit) is written as a
  flat COM even when it is not trivial - the MZ layout is a single 64 KiB
  segment too, so a program fits a COM exactly when it fits that, and the
  header and relocation table go. `$COMPILE EXE` (or CHAIN) keeps the MZ
  header; `$COMPILE COM` / `--emit-com` ask for a COM explicitly. The COM entry
  stub resizes its memory block (INT 21h AH=4Ah) to what the EXE header would
  have reserved - the 64 KiB segment plus the heaps the trimmed runtime keeps -
  so SHELL, CHAIN and DOS allocations still find free memory, and stops with
  DOS error 8 when not even that is available. The driver names the file
  `.COM` when that is what it holds.
- **O19 definite-assignment zero elision** — implemented for stack frames
  (`CanElideFrameZeroing`): a conservative straight-line prefix proof (whole
  variable assignments, FOR headers; aborts at calls/branches/labels reads of
  unassigned locals) drops the per-invocation `REP STOSW`, keeping individual
  zeroing only for dynamic-string handle slots; main frames (temps only)
  always qualify when no error handler exists. Array/ArrAlloc elision is
  roadmap (needs O16). Oracle battery: `tests/diff/DIFF22.BAS` (locals must
  read 0 / "" before assignment on every call, with and without elision).
- **O21 register parameters** (`$OPTIMIZE SPEED`, `Ir/Passes/PrivateCallingConvention.cs`,
  O0282) — a procedure the module owns completely (`IrModule.OwnsProcedureAbi`), called
  only directly and never address-taken, takes word and near-pointer parameters in
  AX,DX,BX,CX and LONG parameters in Watcom's DX:AX/CX:BX pairs until the first value
  that cannot fit; that value and every later one use caller-clean stack overflow. The
  definition and every call site change together, so behaviour is identical. The emitter
  moves word arguments straight into allocated registers when possible and otherwise
  spills the register prefix below BP.
  Runs last in `IrMiddleEndPipeline.RunNativeModule`, once the call graph is final;
  unoptimized output is never touched.
- **O22 dead procedure elimination** (`Ir/Passes/GlobalDce.cs`) — under `Optimize`, a
  procedure nothing calls or takes the address of is removed, and removal cascades to a
  fixpoint: a procedure reached only from other dead procedures, or inlined into every
  caller, goes too. It runs at the end of `IrMiddleEndPipeline.RunNativeModule`, and only
  when `IrModule.OwnsProcedureAbi` holds - a `$COMPILE UNIT` export, or a procedure a
  linked unit, library or object could call by name, is kept regardless. The first
  implementation was the AST tree-shaker `OptReachability`.
- **O23 dead global / data tree-shaking** — partial on the native build. A global gets a
  data slot only once emitted code references it, and `Ir/Passes/LocalizeGlobals.cs` turns
  a write-first scalar global used by one procedure into a local that `Mem2Reg`/`Dce` then
  remove. `GlobalDce`'s sweep of unreferenced globals runs only on the C/LLVM path. The
  retired `OptDeadGlobals` solved dead globals, dead stores and live procedures together
  (the CODEPTR-into-a-dead-global cascade); the IR has no common fixpoint for that yet
  (`docs/optimizations/O0023-dead-global-elimination.md`).
- **O24 multi-concat single-allocation builder** (`EmitMultiConcat` + runtime `rt_strcatn`) — a
  chain or tree of **three or more** string concatenations (`&`/`+`) builds with a SINGLE heap
  allocation and one byte-copy per operand, instead of the pairwise `StrCat` chain's N-1 allocations
  and O(n²) recopying. `FlattenStringConcat` collapses the maximal `&`/`+` tree (over string
  operands) into its ordered list of leaves; `EmitMultiConcat` evaluates every leaf **strictly
  left-to-right**, stages the handles into `rt_catlist`, and `rt_strcatn` then sums every operand's
  length in one pass, calls `StrAlloc` **once**, copies each operand's bytes in order
  (`rt_strcopyinto` re-reads the descriptor, so a heap compaction during the alloc is harmless —
  operands stay live and are relocated with their handles intact), and frees every operand handle —
  consuming them exactly as the equivalent `StrCat` chain would. The result string and the freed
  temporaries are identical; only the allocation count (1 vs N-1) and the bytes copied (O(n) vs
  O(n²)) differ. **Soundness:** because all operands are staged up-front and only then concatenated,
  every leaf must yield a *fresh, independent, freeable* handle that a later operand's evaluation
  cannot invalidate. A literal or a plain string variable does; a function/intrinsic call
  (`LEFT$`/`MID$`/`UCASE$`/a user `FUNCTION`) returns a **shared, volatile result buffer** the next
  call reuses, and an array element / member / pointer deref *borrows* live storage — so
  `FlattenStringConcat` requires every leaf to satisfy `IsReorderableStringExpr` (the same predicate
  O9 uses), and a chain containing any such operand falls back to the pairwise path (which consumes
  each operand immediately after evaluating it). Empty operands (handle 0) read length 0, copy
  nothing and free nothing. This **subsumes** the O9 dead-temp reuse for
  chains of three-plus operands (which it does strictly better — one allocation rather than in-place
  growth at each node); O9's loop self-append (`s$ = s$ + x$`) and two-operand substring-left cases
  keep their `rt_strcatlit`/`rt_strcatvar` in-place paths. Gated on `Optimize`, so pb35/unoptimized
  output is byte-identical (oracle batteries `tests/diff/DIFF94/95/107/108.BAS` still pass via the
  rerouted single-alloc path).
- **O25 subset — pure-function compile-time evaluation** (now `Ir/Passes/PureCallEvaluation.cs`,
  which interprets the callee's IR through `IrConstFold`; the first implementation,
  `CodeGen/OptPureFold.cs` described here, is kept only for `--emit-basic`) — the
  compiler *infers* purity rather than requiring a `CONSTEXPR` keyword: a `FUNCTION` whose
  result depends only on its `BYVAL` arguments (no I/O, no globals/SHARED reads, no `BYREF`,
  no side-effecting statements, and calling only other pure functions) is **pure**. When such
  a function is called with all-compile-time-constant arguments, a small tree-walking
  interpreter (`Evaluator`) executes its body and the call is **replaced by the resulting
  literal** — the function frame, CALL/RET and the whole computation vanish (and, once no
  caller references it, O22 purges the body). Purity is a greatest fixed point over the call
  graph (`ClassifyPure`), so mutually-recursive pure helpers all qualify. **Soundness:** the
  interpreter wraps every intermediate to its node's static type via `WrapToType`, exactly as
  the runtime ALU would at each operation width, so the folded value is bit-identical to the
  executed result (e.g. a 16-bit `INTEGER` product silently wraps); integer-division/MOD by
  zero, an unmodelled operator, a non-constant sub-expression, or exhausting the step
  (500k) / recursion (64) budget simply abandons the fold and emits the genuine call.
  **Sound subset (v1):** integer-typed functions and locals/params only, with
  `IF`/`SELECT CASE`/`FOR`/`DO-LOOP`/`WHILE` and `EXIT FUNCTION`/`FOR`/`DO`; floats, strings,
  arrays, pointers and intrinsics keep the real call (a roadmap extension). Output is
  byte-identical to the unfolded program — the differential harness's pb36 pass (all 241
  batteries) is unchanged, since folding a call to its provably-equal value cannot alter
  observable behaviour.
- **R3 subset — DWORD string copy**: the string runtime's literal/concat copy
  (`EmitRepMovsbWidened`) moves DWORDs plus a &lt;=3-byte tail under `$CPU
  80386` (~4x on long strings) instead of `REP MOVSB`; the copied bytes are
  identical (oracle battery `tests/diff/DIFF40.BAS`, a 386 string storm). The
  whole-TYPE/array block copies were already widened (below).
- **C1/R3 subset — block-move widening**: whole-TYPE copies (and LSET/BCD
  block moves) run word-wide (`REP MOVSW`, 8086-safe) under pb36 and
  DWORD-wide (`REP MOVSD`) under `$CPU 80386`, odd tails byte-copied; the 3.1
  whole-value TYPE compare runs `REPE CMPSW` for even sizes. Oracle battery:
  `tests/diff/DIFF23.BAS` (odd/even TYPE sizes, copy + compare).
- **O2 unreachable-statement elimination** — implemented, first in
  `CodeGen/OptPruner.cs` (now used only by `--emit-basic`; compiled code gets it from
  `IrLowering`, `SimplifyCfg` and `Dce`): statements after an unconditional transfer
  (GOTO/END/EXIT/RETURN/RESUME) drop until the next label; DATA/equates/
  DEFtype/metastatements survive (compile-time effects). Applied recursively
  through IF/SELECT/loop blocks before emission.
- **O7 small-trip unrolling** — implemented under `$OPTIMIZE SPEED`:
  constant-trip INTEGER FOR loops with at most 4 iterations and a small
  straight-line body (no jumps/exits/nested loops/counter writes) unroll
  completely; the counter slot ends on the increment-then-test final value
  (QUIRK 2.28, wrap included). Oracle battery: `tests/diff/DIFF26.BAS`.
- **O9 literal concat folding** — implemented: pure string concatenations
  (`+`/`&` over literals/equates) fold into one pooled literal at the emitter
  (and the `ConstantFolder` now folds `&` for string equates).
- **O10 DEF SEG coalescing** — implemented in `OptPruner`, which now runs only for
  `--emit-basic`: a DEF SEG whose
  window to the next DEF SEG contains only provably segment-transparent
  statements drops; PEEK-family expressions, POKE/BLOAD/BSAVE/interrupts,
  inline asm, user calls and any control flow end the window conservatively.
- **O11 literal pool packing** — implemented (containment + suffix/prefix
  overlap): `"World!"` and `"lo, W"` share the bytes of `"Hello, World!"`.
  Sound because generated code only reads literals (StrMem copies/PrintStr).
- **O8 subset** — zero idiom: `XOR r,r` for constant zeros at expression
  positions (flag-dead by construction). In the modular int16 path, `v% +/- c`
  for a compile-time constant folds to one immediate `ADD AX,imm` (subtraction
  adds `-c`; `c - v` negates then adds), dropping the constant load and the
  push/pop around the second operand - unconditional, since it is both smaller
  and faster (oracle battery `tests/diff/DIFF43.BAS`). The general int16 binary
  path folds a constant operand the same way: `AND/OR/XOR AX,imm` for bitwise
  masks, `ADD/SUB AX,imm` (keeping the `JNO` overflow trap under `$ERROR
  OVERFLOW`), and `CMP AX,imm` for comparisons - the constant may sit on either
  side (commutative ops; an ordering compare with the constant on the left
  mirrors the operator), and the value is taken modulo 2^16, the same low word
  the register path would coerce into BX (oracle batteries
  `tests/diff/DIFF44.BAS` bitwise/compare, `tests/diff/DIFF45.BAS` checked
  add/sub overflow). A comparison against zero collapses further to `OR AX,AX`
  (two bytes, same ZF/SF; the cleared OF is harmless because the signed and
  unsigned conditions reduce to SF/CF tests when OF = 0). A `+/-1` add/subtract
  (modular or checked) folds to `INC`/`DEC AX` (one byte) - INC/DEC still set
  OF so the `JNO` overflow trap is preserved, and they leave CF alone, which
  the add/sub paths never read (oracle battery `tests/diff/DIFF46.BAS`). The
  32-bit (LONG/DWORD) binary path folds a constant the same way into immediate
  pair ops - `AND/OR/XOR` on the low word in AX and high word in DX, and
  `ADD AX,imm`/`ADC DX,imm` (`SUB`/`SBB`) keeping the `JNO` trap, and `=`/`<>`
  subtracting the halves to test for zero (against `0` the operand's own
  `AX|DX` already decides, so the subtract is skipped - the common `ptr& = 0`)
  - dropping the constant's CX:BX load and the push/pop dance (oracle battery
  `tests/diff/DIFF47.BAS`).
- **O15 subset — UDT copy/compare lowering** — the whole-TYPE block copy and
  `=`/`<>` compare are already lowered to word/dword-wide `REP MOVSW`/`MOVSD`
  and `REPE CMPSW` (the C1/R3 wide-op work). Added here: a self-copy
  (`rec = rec`, structurally identical non-string lvalue) is elided as a pure
  no-op, and a self-compare folds to its constant truth (`rec = rec` -> -1,
  `rec <> rec` -> 0; memcmp of identical bytes is always equal, NaN-immune).
  Field access is already a direct constant-offset memory access (zero-cost).
  Full scalar replacement / register-resident UDT fields await O5 register
  allocation. Oracle battery: `tests/diff/DIFF34.BAS`. Escape-blocked types
  (dynamic string handles) keep the real copy/compare.
- **O4 divide subset** — `x \ 2^n` and `x MOD 2^n` lower to shift/mask
  sequences with the PB truncation fix-up (signed forms bias by `2^n - 1`
  before the arithmetic shift; MOD reconstructs the dividend-signed remainder
  as `((x + b) AND mask) - b`), 8086-safe shift counts (CL beyond four 1-bit
  shifts, never the 186+ immediate form), DWORD forms unsigned (plain
  `SHR`/`AND`). Legal under every $ERROR mode - a positive constant divisor
  can neither raise error 11 nor overflow a quotient. Oracle battery:
  `tests/diff/DIFF27.BAS`. And when a `MOD 2^n` is only *compared to zero* -
  the everyday even/odd test `IF n MOD 2 = 0` - even the mask reconstruction is
  dead: `(x MOD 2^n) = 0` iff `(x AND (2^n-1)) = 0` for every sign (the sign
  fixup changes the remainder's value but not whether it is zero), so the
  condition becomes `AND ax,mask` driving the branch on its own flags -
  three instructions where the full modulo was eight. Oracle-verified over
  negative dividends and MOD 2/4/8; battery `ParityTestIsAMask`.
- **O12 float demotion (first wave)** — implemented, first in the retired
  `CodeGen/OptFloatDemotion` pass, now `Ir/Passes/FloatDemotion.cs` (FOR counters only): SINGLE/DOUBLE variables whose writes are
  FOR headers with foldable integral bounds (plus integral constant resets)
  and whose reads all sit in value-exact contexts (no `/`/`^`, no float
  literals, no calls over the value, no USING/WRITE#) silently re-type to
  INTEGER/LONG - the accidental-float counters of DOS-era code run on
  integer registers again. Range proofs respect SINGLE's 2^24 exact-integer
  bound; call arguments (BYREF), INPUT/READ/SWAP targets, INCR (unbounded),
  non-integral CASE comparisons and inline asm/indirect flow block or kill
  the pass. Oracle battery: `tests/diff/DIFF28.BAS` (demoted and blocked
  twins side by side).
- **O14 tail-call subset** — implemented in two shapes. (1) *Self-call*: a
  self-call in tail position (last statement of the body or of trailing
  IF/SELECT arm chains) rewrites its parameter slots in place and jumps back
  to the frame entry, re-zeroing locals exactly like a fresh invocation -
  recursion in constant stack space (60 000-deep tail recursion completes
  where the genuine compiler's default 2 KiB stack dies at ~170 frames).
  (2) *General (cross-procedure) tail call*: a SUB A whose last action is
  `CALL B(args)` (B another in-module SUB) tears down A's frame, lays B's
  whole call frame (return address + arguments) at A's caller's pre-call SP
  boundary, and `jmp`s B's entry - so B's own `RET nb` returns straight to
  A's caller, removing one frame + return per tail call (mutual recursion
  through two procs runs in constant stack). The teardown accounts for A's
  and B's argument-byte counts independently (B's return-address slot lands
  at `[BP+2+(na-nb)]`), so the convention's callee-cleans `RET n` discipline
  stays balanced even when A and B take different argument bytes. Conservative
  gates (both shapes): every parameter a small (≤4-byte) BYVAL non-float
  scalar, numeric-only locals (no string/FLEX cleanup pending), no ON ERROR,
  no GOSUB, a stack callee-cleans convention (not CDECL, not a register
  convention), no capturing-lambda env. The general shape additionally
  requires B to be a defined in-module SUB (a known local jump target) and is
  not applied to FUNCTIONs - a FUNCTION's result-load epilogue, and a
  discarded FUNCTION result's StrFree / FPU pop, must still run, so those
  fall back to an ordinary CALL. Oracle batteries: `tests/diff/DIFF29.BAS`
  (self-recursion + BYREF/blocked twins), `tests/diff/DIFF87.BAS` (mutual
  recursion, a forwarding call with a different argument count, and a
  deliberately non-tail call that stays an ordinary CALL).
- **O18 subset — interprocedural constant propagation** — implemented, first in the
  retired `CodeGen/OptIpcp` pass, now `Ir/Passes/IpConstantProp.cs`: a scalar parameter that receives the same
  compile-time constant at every call site and is never written (directly or
  via a BYREF pass to another proc, in statements or expressions) reads as
  that literal inside the callee - feeding O1 folding, O2 dead-code and O17
  branch elimination there. The call ABI is unchanged (the argument is still
  passed), so output is identical; only the callee body specializes. Disabled
  wholesale when any procedure address is taken (CODEPTR / CALL DWORD), whose
  indirect call could pass an unseen argument. Leaf-frame zeroing elision is
  O19; the internal register calling convention remains roadmap. Oracle
  battery: `tests/diff/DIFF38.BAS`.
- **O6 inlining subset** — implemented (first wave, since replaced by the IR
  `Inliner`, which inlines non-recursive procedures within a size budget): a small **leaf** SUB/FUNCTION inlines as
  its body at every call site - the frame, CALL and RET overhead disappear and
  (when every call inlines) the procedure is reachability-purged from the image.
  BYVAL scalar arguments evaluate once into fresh per-inline frame temps (effects
  and order preserved); the body's statements emit with every read and write of a
  parameter, body local or the result variable remapped onto those temps (so two
  inlinings - or a self-mutating BYVAL param at two call sites - never collide),
  body locals start zeroed exactly like a real frame, and a FUNCTION's result is
  the value left in the result temp. Conservative leaf gate: BASIC convention only,
  not STATIC, no ON ERROR, no closure/capture, BYVAL scalar parameters only, and a
  body of at most a few plain scalar assignments and LOCAL declarations - no calls,
  loops, labels, GOTO/GOSUB/RETURN, EXIT, SELECT or nested procs (the trivial
  single-result-assignment FUNCTION is the fast path, emitting the expression
  straight into the registers with no result temp). The reachability purge
  (`OptInlining.FullyInlinedProcedures`) only fires for a self-contained main and
  bails the moment a procedure's address is taken (CODEPTR) or the program uses any
  error handling - either of which can force a real call that must keep the body.
  Anything uncertain falls back to the genuine call, so output is byte-identical.
  Oracle battery: `tests/diff/DIFF30.BAS` (mixed eligible/ineligible callees,
  side-effecting and nested arguments).
- **O16/O17 subset — check & branch elimination** — implemented: a constant
  IF/ELSEIF condition selects its arm at compile time and the dead arms are
  not emitted (SCCP-lite, cascading through the ELSEIF chain; the folder is
  pure so dropping the untaken arm is sound). Under `$ERROR BOUNDS ON`, an
  array access with a constant index provably inside the static DIM bounds
  drops its Error-9 check entirely (a check that *could* fire is kept, and a
  constant out-of-range index is already a genuine compile error). Oracle
  battery: `tests/diff/DIFF37.BAS`. Full SSA range-narrowing/GVN/LICM remain
  roadmap.

  **A loop statement's own program point is not its entry environment**, and
  that was the one place the interval lattice said otherwise.
  `IntervalRangeAnalysis.Run` snapshots the environment in front of every
  statement, which is right for an `IF` (its condition runs once, on entry) and
  wrong for a loop, whose pre-test runs again on every back edge with
  loop-carried values. `TransferLoop` knew this and overwrote the loop's point
  with the widened invariant — but it is the only writer, and it only runs when
  the loop is *analyzable*. A loop whose body the analysis refuses (a procedure
  call, `INPUT`, `EXIT SUB`, `GOTO`, …) kept the snapshot, so
  `i% = 0 : WHILE i% < 3 : i% = i% + 1 : Note i% : WEND` read `i` as `[0,0]` at
  the test, `TryEmitRangeComparison` folded `i% < 3` to a constant TRUE
  (`MOV AX,-1`) and **the program never terminated**. The snapshot is no longer
  taken for `ForStmt`/`DoLoopStmt` at all; absence from the map means Top, which
  is the honest answer. The retired lattice's tests pinned both halves; the IR range
  analysis (`Ir/Analysis/IrRangeAnalysis.cs`) is covered by `RangeComparisonFoldingTests`
  and `RelationalRangePropagationTests`, which keep the same property — the refused loop
  has no point, the analyzable one still has its invariant. `FOR` loops were
  never affected: their counter comes from `_forRanges`, not the lattice.
- **O17 SSA + SCCP mid-end** — implemented first in a `CodeGen/Ssa` mid-end, since deleted;
  SSA is now `Ir/Passes/Mem2Reg.cs` over the IR and SCCP is `Ir/Passes/Sccp.cs`. The original: a real
  static-single-assignment pipeline now runs between binder and emitter for
  structured bodies. `ControlFlowGraph` builds basic blocks over straight-line
  code, IF/ELSEIF/ELSE, and FOR / pre-test or infinite DO-WHILE/UNTIL loops
  (back-edge to the header, so loop phis form; the FOR counter is treated as an
  implicit write and never tracked), with EXIT SUB/FUNCTION/FOR/DO and END as
  region exits and EXIT/ITERATE wired to the enclosing loop. SELECT CASE is
  modeled conservatively as an opaque multi-way branch (every arm and the
  no-match path reachable, the subject and selector expressions recorded as
  reads) so SCCP/DSE analyze SELECT bodies instead of bailing; EXIT SELECT is
  wired to the merge. It still bails on post-test loops, GOTO/labels, GOSUB,
  ON ERROR or any construct it cannot model precisely - so every graph it
  produces is sound; the cyclic constant lattice converges because the lattice
  is monotone. `DominatorTree` computes immediate dominators
  (Cooper-Harvey-Kennedy) and dominance frontiers (Cytron); `SsaForm` places phi
  functions and renames every non-escaping integral scalar local/global into
  versioned values, mapping each read to the version that reaches it
  (variables that escape via a call BYREF, an address intrinsic or any opaque
  statement are conservatively dropped). `Sccp` then solves the constant lattice
  and block reachability together (Wegman-Zadeck): a branch whose condition
  folds constant lights only its taken edge, so phi merges ignore dead arms, and
  PB's zero-initialized locals make uninitialized reads provably zero. The
  arithmetic is delegated to the emitter's `ConstantFolder` (via leaf
  substitution) and every stored value is wrapped to its variable's type, so a
  proven constant equals the exact value the program computes. The emitter folds
  each proven read (`TryEmitProvenConstant`) - cross-block constant propagation
  the local folder cannot do - disabled under `$ERROR OVERFLOW/NUMERIC` (a
  folded constant would skip the runtime trap the real arithmetic must still
  raise). Oracle battery: `tests/diff/DIFF48.BAS` (and `DIFF49.BAS` for loops);
  unit coverage was in the retired `CodeGen/SsaTests` (CFG, dominators/frontiers, SSA
  renaming, SCCP); today `PowerBasic.Compiler.Tests/Ir/Mem2RegTests.cs` and
  `PowerBasic.Compiler.Tests/Ir/SccpTests.cs` cover the IR equivalents. This is the mid-end the deeper
  O16/GVN/LICM passes will build on.
- **O2 SSA dead-store elimination** — implemented first in the retired `CodeGen/Ssa` DeadStore pass,
  since deleted; now `Ir/Passes/DeadStoreElim.cs` and `Dce`. The original:
  an aggressive mark-sweep over the SSA removes assignments to non-escaping
  tracked scalars whose version is never really read - either the value is dead
  outright, or SCCP already folded every read to a constant, so the store that
  produced it is now pointless. Liveness is seeded from real (unfolded) reads in
  statements that are not themselves removable and from branch conditions, then
  propagated through phi inputs and the right-hand sides of kept assignments, so
  a value kept alive only by a dead copy chain still dies. Only literal / equate
  / variable-copy right-hand sides qualify (they cannot trap and have no side
  effects, so dropping the store is unobservable); the emitter skips the dead
  statements. Composes with SCCP - `x% = 5 : PRINT x%` folds the print to 5 and
  then drops the assignment entirely. Oracle battery: `tests/diff/DIFF50.BAS`.
- **Promotion lowering (O12/O17 family)** — implemented: assignments of
  +,-,*/negate trees over 16-bit integral leaves into 16-bit integral
  targets run on the plain 16-bit ALU - the low bits of the exact x87
  result ARE the modular result at every depth, so the FPU round-trip the
  integral-promotion semantics would otherwise cost disappears; checked
  arithmetic stays integral in the binder and never reaches the lowering.

**Measured** (hello world, current runtime): pb35 **14 254 bytes** on disk /
~192 KiB resident → the optimized general path uses a trimmed COM / 64 KiB
resident, with output verified running in DOSBox. Acceptance gate: the differential harness re-runs every pb35 battery
with `--dialect pb36` against genuine PBC 3.50 — byte-identical output
required; unit coverage in `PowerBasic.Compiler.Tests/CodeGen/OptimizerTests.cs`.
Everything below this section remains the roadmap for the next waves.

## What's left — the next optimizations (priority order)

This list was written against the syntax-level emitter and its SSA mid-end
(the former `CodeGen/Ssa` mid-end), both since retired; the routines it names are the ones that
existed then. The IR middle end now carries SSA, SCCP, GVN, LICM and dead-store
elimination (`docs/PIPELINE.md`), and each item's current state is on its page in
[docs/optimizations/](optimizations/README.md). Every pass must keep the
differential harness's output identical.

0. **Dead frame-store elimination (blocked on instruction recording).** Once redundant-load
   elimination has removed the last reader of a spill cell, the store into it is dead - the
   max-scan idiom leaves exactly one such `MOV [BP-8],AX` per iteration. Proving it dead means
   proving nothing else touches the cell, and the def/use records the assembler keeps do not
   cover every instruction that can: `LEA`, `PUSH mem`, the `ADD [mem],imm` read-modify-write
   forms and the indirect jumps all reach memory unrecorded, so a whole-procedure "no reader"
   scan over the records alone is unsound. (This does NOT affect load forwarding itself, which
   requires an unbroken chain of *recorded*, byte-adjacent instructions between store and load -
   an unrecorded one is precisely what ends its scan.) Recording those forms, or having the code
   generator declare the compiler-temp region of the frame, unblocks it.
1. **O5 register allocation (the big speed win, partially landed).** Most locals
   are still stack cells. A real allocator keeps hot locals in registers across a
   region, using the SSA liveness:
   - *8086*: SI/DI are the only safe callee-stable GP registers (BX/CX/DX/AX are
     the evaluation/ABI scratch). **Done so far**: an SI/DI-clean FOR loop keeps
     its counter in SI *and* one hot 2-byte INTEGER accumulator in DI
     (`TryEmitForCounterInRegister` + the residency paths; battery DIFF52) - the
     per-iteration cell load/store of both disappears. The one DI register goes to
     the **hottest** value, not just the first: `FindAccumulator` prefers a
     *self-referential* accumulator (`acc = acc OP …`, or `INCR`/`DECR` - a value
     carried across iterations) over a variable merely assigned each pass. A loop
     with a throwaway `scratch = i AND 7` before `acc = acc + scratch` keeps `acc`
     resident and reads `scratch` from memory into the accumulate op
     (`ADD DI,[bp-scratch]`); parking the scratch instead would leave the hot value
     loading and storing every iteration (battery `HotAccumulatorWinsTheRegister`). A **nested** INTEGER loop
     under an SI-resident outer keeps *its* counter in DI instead of an accumulator
     (`TryEmitNestedForCounterInRegister`; battery DIFF90): both counters live in
     the two safe index registers, so neither spills to the stack. Two levels is the
     hard limit - SI and DI are the only callee-stable index registers, and they have
     no 8-bit halves, so a third level falls back to memory (`IsNestedRegisterableFor`
     keeps the nest leaf-only). The inner counter is flushed to its cell on loop exit,
     so a post-loop read sees the increment-then-test end value. A **DO/WHILE/LOOP** (no
     counter, so SI is free) likewise keeps one hot INTEGER accumulator in SI when its body is
     SI/DI-clean and its loop tests are SI-clean (`TryEmitDoLoopInRegister`; battery DIFF96) -
     the first generalization past the FOR-loop shape. A DO loop has no counter, so **both** SI
     and DI are free: a second hot INTEGER accumulator lives in DI (two register-resident
     accumulators at once). The clean-body proof
     also accepts a **conditional** (`IF`/`ELSEIF`/`ELSE`) whose test is SI-clean and whose
     arms are themselves SI-clean (battery DIFF91) - the branch touches no GP register, so
     the counter in SI and any DI resident survive it, covering the common
     `FOR i … : IF c THEN s = s + i : NEXT` conditional-accumulate shape. **The 8086 tier is complete** (2026-07):
     SI/DI are the register file's ONLY callee-stable registers, and residency now
     covers every region shape where repetition amortizes the load/flush - all loop
     forms, two-level nests, dual accumulators, branch-tolerant bodies. Straight-line
     residency cannot pay (a single use costs one cell access either way), and
     cross-call residency is ABI-impossible on 8086 (callees own SI/DI as scratch).
     The multi-register generalization (several hot LONG/INTEGER locals resident at
     once) is definitionally the 386 tier below - it needs C1's EAX-representation
     and is tracked there.
   - *386/486*: a true win — six 32-bit GP registers (EAX-EDX, ESI, EDI) and
     EBX/ESI/EDI survive the internal ABI, so several hot LONG/INTEGER locals
     can live in registers at once. Pairs with the C1 DX:AX→EAX representation
     change.
   - **8-bit sub-register packing** (user-suggested): two non-escaping BYTE
     locals can share one 16-bit register's halves (e.g. `DL`/`DH`, `BL`/`BH`).
     Sound only when the allocator proves neither half is clobbered by an op
     that writes the whole 16-bit register (MUL/DIV/string ops touch AX; LEA/
     address math touches BX/SI/DI) — so AX's halves are poor candidates but
     BX/DX halves work for BYTE-heavy code. Best done inside the allocator,
     which already tracks per-register liveness, rather than as a separate pass.
   - Hard parts: spilling, the call ABI (calls clobber AX/BX/CX/DX), ON ERROR
     re-entry (a handler must see memory, not registers), and string/FLEX
     locals (handles the epilogue must free). Gate conservatively, like O5.
2. **O9 string-temp reuse (user-suggested).** `LEFT$/RIGHT$/MID$/`concat build a
   fresh heap temp per expression node today. With the SSA live ranges, a temp
   whose handle is dead can be reused for the next string temp instead of
   alloc/free per node, and a whole-string `MID$(s,i)` over a fixed buffer can
   reuse an existing local's storage. Cuts heap churn and the descriptor-table
   pressure. Lower risk than register allocation (no ABI concerns) - a good
   next target. ✅ first step done — **self-concat** `s$ = s$ + rhs` (append) *or*
   `s$ = lhs + s$` (prepend), where the other operand is a string literal or bare
   variable: s$'s handle is passed straight to `StrCat` (which copies both operands
   then frees them) and the result stored, dropping the redundant `StrDup` of s$ and
   the `StrAssign` free — one fewer full copy of the growing string per concat; pure
   codegen, no heap-routine change (`tests/diff/DIFF83.BAS`). ✅ second step done —
   **in-place literal self-append**: `s$ = s$ + "literal"` calls a new `rt_strcatlit` runtime
   routine that, when `s$` is the topmost heap block (and there is room under the `$STRING`
   cap), appends the literal bytes straight after `s$`'s data and grows the block in place,
   keeping the SAME handle — so an `O(n)` build loop is `O(n)` total instead of recopying the
   whole string each append. A literal needs no heap temp, so `s$` stays topmost across loop
   iterations; when `s$` is not topmost the routine falls back to the exact `StrMem`+`StrCat`
   path, so the result is always identical (`tests/diff/DIFF94.BAS`). ✅ third step done —
   **in-place variable self-append**: `s$ = s$ + v$` (`v$` a bare string variable) reads `v$`'s
   RAW handle (no `StrDup` temp, so `s$` stays topmost) and `rt_strcatvar` copies `v$`'s bytes
   heap-to-heap straight after `s$` when topmost, leaving `v$` intact; this also covers the
   self-double `s$ = s$ + s$` (the destination begins exactly where the source ends and `REP
   MOVSB` copies forward, so no byte is read after being overwritten), and falls back to
   `StrDup`+`StrCat` when `s$` is not topmost (`tests/diff/DIFF95.BAS`). ✅ fourth step done —
   **concat-chain dead-temp reuse**: in a left-associative chain `a$ + b$ + c$ = (a$ + b$) + c$`
   the inner concat produces a fresh, dead, topmost temp, so the next barrier-free operand
   (literal or variable) is appended to it in place (reusing `rt_strcatlit`/`rt_strcatvar`)
   instead of allocating a new `StrCat` result at every node — `O(n)` rather than `O(n²)`. Sound
   because the left is a temp (operands are only read as raw handles, never mutated); the runtime
   checks topmost and falls back to a copy otherwise (`tests/diff/DIFF97.BAS`). ✅ **closed** (2026-07): the remaining shapes decompose —
   **non-left-leaning trees** with 3+ safe leaves already flatten into the O24
   single-allocation builder (`FlattenStringConcat` collects both sides recursively;
   pinned by an execution test over right-nested and mixed trees), a **2-operand**
   concat is a single `StrCat` allocation (already minimal), and **barrier operands**
   (call/intrinsic results sharing a buffer) are excluded for *soundness*, not economy —
   staging them would alias (`f$()&g$()&h$()` would read "hhh"), so the pairwise
   consume-immediately path is the optimal sound strategy there. String-intrinsic
   results assigned to variables move their handle (`StrAssign` adopts, frees old) —
   no copy to save. O9 is complete; a further SSA-liveness generalization has no
   remaining profitable target.
3. **GVN / cross-block CSE.** (Now `Ir/Passes/Gvn.cs` and `Ir/Passes/Licm.cs`; the history below
   names the retired `OptCommonSubexpr` pass.) ✅ first step done: `OptCommonSubexpr` inherited its
   live value cache from before an `IF` into the (dominated) branches, so a value computed
   before the IF and recomputed inside a branch reloads the slot instead - the common
   `y*320+x` "compute then reuse in a branch" pattern. Gated on barrier-free conditions;
   byte-identical across the full harness. ✅ second step done (`RetainPastMerge`): the
   value now flows PAST the merge too - an inherited entry survives the join (instead of the
   whole cache being cleared) when no branch can have overwritten its inputs, so a value
   computed before an IF and reused *after* it reloads as well. Sound only when every branch
   is a flat, call-free straight line (`IsRetainableBranch`), so `CollectWrites` captures the
   exact write set; nested control or a call falls back to the conservative clear. Battery
   `tests/diff/DIFF67.BAS`. ✅ third step done: the same inherit + `RetainPastMerge` now also
   covers `SELECT CASE` joins (barrier-free subject and selectors), so a value flows into the
   arms and past the merge exactly as for an IF (`tests/diff/DIFF68.BAS`). ✅ fourth step
   done — **redundant-load elimination**: a repeated array-element read `a%(i%)` with no
   intervening write to the array or an index name reloads the first read's stashed value
   instead of re-reading memory. A safe array read (`CacheableArrayReadSymbol`: plain static,
   non HUGE/VIRTUAL/ABSOLUTE, 2-byte non-float element, simple name/literal indices) is now a
   cacheable CSE leaf keyed by array symbol + indices; any write to the array (any element),
   to an index, or a barrier invalidates it, a write to a *different* array keeps it live
   (`tests/diff/DIFF69.BAS`). ✅ fifth step done — **reuse through loop pre-headers**
   (2026-07): a value computed before a FOR/DO loop whose (retainable, call-free) body never
   writes its inputs is inherited INTO the body (every iteration reloads the pre-loop slot)
   and survives PAST the loop (the zero-trip path falls through with the same survivors);
   the body's writes and the FOR counter are invalidated up-front, not incrementally, since
   a pass-N write must also kill the value for pass N+1's start. Cross-block CSE/GVN at the
   AST tier is complete; further generalization (arbitrary CFG value numbering) lives in the
   SSA mid-end's GVN.
4. **LICM (loop-invariant code motion).** ✅ done for **FOR and DO/WHILE loops**
   — and for bodies **containing IF/SELECT blocks** (2026-07): the write-set scan
   unions every conditional write, unconditionally-evaluated expressions (flat
   statements, the IF's first condition, a SELECT's subject) still hoist, and
   branch-only expressions stay conditional. Previously any branching disabled
   LICM for the whole body. Original scope note:
   (`OptCommonSubexpr.AnalyzeLicm` + `CodeGenerator.EmitLicmPreheader`): a pure integer or
   modular-int16 subexpression in a flat loop body whose operands are all loop-invariant is
   hoisted to the preheader (computed once into a CSE frame slot via the existing
   DEFINE/reload mechanism) and reloaded each iteration. For a FOR loop "invariant" excludes
   the counter; a DO/WHILE loop has no counter (the analysis takes a nullable counter), so
   invariance is simply "not written in the body". Zero-trip-safe: only fires under
   `$OPTIMIZE SPEED` with no checked arithmetic / error handler, and `\`/`MOD` need a
   constant non-zero divisor, so no trap can fire in the preheader of a loop the body skips.
   Battery `tests/diff/DIFF66.BAS`; DO/WHILE covered by `DoLoopLicmTests`. Still to do:
   hoisting loads (needs alias/memory-SSA).
5. **Induction-variable strength reduction.** ✅ first shape done (O6b): a FOR loop whose
   single-statement body reads a static rank-1 INTEGER array by the loop counter
   (`x% = a%(i%)`) steps a DS-relative pointer (advanced by `elementSize*step` per
   iteration) instead of recomputing `base + (i-lbound)*size` - the hot path becomes a
   plain load with no per-iteration multiply. Gated very conservatively ($OPTIMIZE SPEED,
   constant STEP, no bounds/overflow/numeric checking, no aliasing/calls); byte-identical
   under the harness (battery `tests/diff/DIFF64.BAS`). Array STORES `a%(i%) = expr` also
   step the pointer now (the value lands in AX via the normal expression emitter, BX
   saved/restored across it, then `MOV [BX], AX`; `expr` must not reference the array, so
   there is no read-after-write through the stepped pointer; battery `DIFF65.BAS`). ✅ widened
   to **signed-LONG (4-byte) element arrays** for both read and store: the pointer steps by 4
   (two 8086-safe shift-by-1), the LONG value moves as DX:AX (battery `DIFF76.BAS`). ✅ the
   **accumulate loop** (`acc = acc OP a(i)`, the commonest loop there is) now keeps its element
   pointer in **BX** across the whole loop rather than in a frame slot, alongside the SI counter
   and the DI accumulator: the body is `CMP SI,[limit] / JG done / ADD DI,[BX] / ADD BX,2 /
   ADD SI,1 / JMP top` and no subscript arithmetic survives at all. The pointer is only parked
   when the body matches that exact shape (`MatchSteppedAccumulateBody`), which is precisely the
   shape whose emission fetches the element as the ALU op's memory operand and therefore touches
   BX for nothing else. Battery scenario `AccumulateOverArrayIsHandQuality`. Broader
   shapes (multiple arrays, non-counter index strides) remain.
7. **Constant subscripts cost no code.** `a(7)` on a static array with in-range compile-time
   subscripts is a bare displacement - the whole `MOV AX,k / SHL AX,1 / MOV BX,AX` scale-and-add
   (plus a PUSH/POP pair per extra dimension, and the store's staging around it) collapses into
   the memory operand. An out-of-range constant keeps the ordinary path, where `$ERROR BOUNDS`
   raises Error 9 and the unchecked 16-bit address arithmetic wraps exactly as before.
6. **Copy propagation.** ✅ done (first as the retired `CodeGen/OptCopyProp` pass; in the IR
   middle end a copy disappears in `Ir/Passes/Mem2Reg.cs` SSA renaming and `Ir/Passes/Gvn.cs`): a copy `y = x` (RHS a
   bare read of another tracked scalar of the same type) redirects every read of `y` to
   `x`'s cell and drops the copy; sound because the source must be assigned at most once
   (its cell is stable across the live range) and copy chains resolve to the root whose
   cell is actually written, so a removed copy never leaves a read on an unwritten cell.
   Composes with the SSA dead-store pass; byte-identical across the full harness.
7. **Reciprocal-multiply division by a constant.** `x \ 10`-style divides by a
   non-power-of-two constant become a multiply by a magic reciprocal plus a
   shift (the standard libdivide trick) - removes the runtime divide loop;
   pairs with the two-digit-table number formatter (R3).
8. **SELECT → jump table.** ✅ done (`CodeGenerator.TryEmitSelectJumpTable`): a 16-bit
   `SELECT CASE` whose arms are all single integer-constant cases (no ranges/IS) with a
   dense value span (≥4 cases, span ≤256 and ≤4×cases) dispatches through a word table -
   subtract the minimum, one unsigned bounds check, then `JMP [table + index*2]` to the
   matching arm (CASE ELSE / no-match → the default). The same arm runs as the compare
   chain, so output is byte-identical (battery `tests/diff/DIFF62.BAS` under pb35 + pb36).
9. **O16 range/value lattice.** Extend SCCP to intervals/known-bits so types
   narrow (LONG that fits a BYTE runs as BYTE), `$ERROR` checks that provably
   can't fire are dropped, and more branches fold. The widest remaining mid-end.
   ✅ FOR-counter range lattice landed — registered by `EmitFor` (disposable scope,
   strict call-free counter-stable body) and applied to two of the three named uses:
   (a) **bounds-check elimination** — an array index that is a FOR counter, an affine
   counter expression (`a(i)`, `a(i±k)`), or the sum/difference of two range-known operands
   (`a(i+j)`, `a(i-j)` with `j` a derived range-known var) whose `[lo,hi]` lies inside the
   array bounds drops its Error-9 check under `$ERROR BOUNDS ON` (`IndexRangeOf` now combines
   two range-known operands by interval arithmetic — an over-approximation that is sound for
   every consumer; `tests/diff/DIFF77.BAS`, `tests/diff/DIFF89.BAS`). `IndexRangeOf` also bounds
   `x AND m` (m a non-negative constant) to `[0,m]` for any `x`, `x MOD k` (k constant) to
   `[-(|k|-1),|k|-1]` (to `[0,|k|-1]` when `x ≥ 0` is provable), and `x \ k` (k constant) by
   dividing the endpoints (truncated divide is monotonic in the dividend), so masked / modular /
   scaled-down indexing `a(h AND mask)` / `a(i MOD n)` / `a(i \ 2)` drops its check too
   (`tests/diff/DIFF92.BAS`, `tests/diff/DIFF93.BAS`);
   (b) **branch folding** — a signed comparison of such a range against a constant whose
   result is invariant over the range folds to the constant boolean in ordinary code
   (`TryEmitRangeComparison`/`FoldRangeCompare`; `tests/diff/DIFF78.BAS`);
   (c) **overflow-check elimination** — an INTEGER add/subtract over an affine counter
   range that stays inside 16 bits drops its Error-6 check under `$ERROR OVERFLOW ON`
   (`ProvablyNoOverflow`; `tests/diff/DIFF79.BAS`); the same proof extends to LONG
   add/subtract whose exact value range stays inside the signed 32-bit range, dropping the
   32-bit `ADD/ADC` (`SUB/SBB`) Error-6 trap (`ProvablyNoOverflow32`; `tests/diff/DIFF87.BAS`);
   (d) **divide-by-zero guard elimination** — an INTEGER `\`/`MOD` whose divisor is a
   counter range excluding zero drops its always-emitted Error-11 guard, in ordinary code
   (`DivisorNonZero`; `tests/diff/DIFF80.BAS`); and
   (e) **operation narrowing** (2026-08) — a 32-bit comparison or integral multiply whose
   operands the lattice proves BOTH fit one 16-bit word runs on the 16-bit ALU: one
   `CMP AX,BX` plus the ordinary -1/0 materialization instead of the nine-instruction
   SUB/SBB/OR/TEST sequence, one `IMUL`/`MUL BX` instead of the three-MUL `rt_lmul` call.
   Sound because a value inside a word equals its own sign/zero extension (so the high
   halves cannot change the ordering) and `int16*int16` / `uint16*uint16` always fit the
   32-bit result. The proof runs through `NarrowRangeOf`, which is deliberately stricter
   than `IndexRangeOf`: EVERY node of the operand tree must fit a word, so no intermediate
   can have wrapped and made the mathematical range a fiction — the difference matters only
   when the range *replaces* an operation rather than merely bounding it
   (`tests/diff/DIFF112.BAS`, `OptimizerTests`).

   **Three folding bugs the wrap-in-place dialects exposed** (2026-08). PB 2.0+ computes integral
   `+ - *` in floating point, so its intermediates never wrap; the Microsoft lineage, Turbo Basic
   and anything under `$COMPAT` keep the arithmetic integral and wrap in place. Every optimizer
   assumption that quietly relied on "arithmetic does not wrap" was therefore wrong there, and
   nothing tested it - no harness compiles those dialects with the optimizer on:

   - **Constant folding ignored the wrap.** `32767 + 18` folds to 32785 and runs as -32751. SCCP
     propagated the folded value, so every later use saw a number the program never computes.
     `Sccp.Fold` and the emitter's fold paths now abandon a fold when any COMPUTED node's value
     leaves its own type - the real arithmetic then wraps correctly by construction. (A literal is
     not checked: it carries what the source wrote and is coerced by its consumer.)
   - **CSE gave a slot to a constant subtree.** `-100` is a subtree - a negate over a literal - and
     two of them in one statement run made it a "common subexpression". But the emitter folds the
     defining occurrence to a literal and emits nothing for it, so the second occurrence reloaded a
     slot nothing ever wrote. A constant-foldable subtree is never a CSE candidate now; it would
     never be worth a slot anyway, since a literal load beats a memory reload.
   - **`IndexRangeOf` composed ranges through wrapped intermediates** (below).

   All three were found by a generative fuzzer - 120 random programs of nested arithmetic, bit
   operations and comparisons - swept optimized-versus-faithful across the dialects. That sweep is
   now the standing bug hunt, and `SelfDifferentialTests` pins one case of each in CI.

   **`IndexRangeOf` is exact by construction** (2026-08). It used to compose mathematical ranges
   without asking whether each node's own type could hold the result, which is fine while the
   arithmetic cannot wrap — and PB 2.0+ arithmetic cannot, because `+ - *` over integral operands
   are computed in floating point. But that is a *dialect* property: the Microsoft family, Turbo
   Basic, and anything under `$COMPAT` or checked arithmetic wrap in place, and there a composed
   range that has left its type says nothing at all. Under `--dialect qb45 --optimize`,
   `IF (i% + i%) \ 6000 > 0` with `i% = 20000` folded to TRUE from the mathematical 40000\6000 = 6
   while the program really computes (-25536)\6000 = -4 — the optimizer changed what the program
   printed. Every node's range is now checked against its own type (a promoted float node against
   the x87 mantissa instead), so a wrapped intermediate yields "unknown" and every consumer -
   bounds, overflow and divide-by-zero elimination, comparison folding, the derived-range run -
   inherits the fix. Pinned by `SelfDifferentialTests`, which compiles a program both ways and
   diffs what it prints; that harness exists because no oracle battery compiles a non-pb35 dialect
   with the optimizer on.

   **The range map itself got sharper** (2026-08) — the lattice is meant to answer "which
   variable has which bounds *here*", so the places where it used to give up now cost far less:
   - **A call is no longer a wall.** An unmodelled call used to reset every tracked variable to
     unknown. It now invalidates only what the callee can actually reach: module-level data,
     `STATIC`/`SHARED` variables, this frame's parameters (a BYREF one aliases the caller's cell)
     and every variable the statement names (an argument may be passed BYREF). A procedure's
     private locals keep their ranges across the call. The permission for that rests on one
     precondition, checked once per body by the reflective node walk: nothing in it takes an
     address (`VARPTR`/`STRPTR`/`CODEPTR`…), stores through a pointer, `POKE`s, runs inline
     assembly, or declares a lambda / nested procedure that captures the frame. When something
     does, the old clear-everything behaviour returns.
   - **`SELECT CASE` refines like `IF`.** Each arm now runs with its subject narrowed to the hull
     of that arm's selectors — `CASE 0 TO 7`, `CASE 4`, `CASE IS <= 5` — and the arms' exits join
     (plus the unmatched fall-through when there is no `CASE ELSE`). Previously a SELECT was an
     opaque barrier.
   - **Refinement starts from the type, not from nothing.** A variable always lies inside its own
     type's range, so a one-sided test (`IF x% <= 5`) now yields the usable interval
     `[-32768, 5]` instead of an unbounded one.
   - **Labels are honest join points.** A label used to inherit the straight-line state, which is
     wrong as soon as a `GOTO`/`GOSUB`/`ON ERROR` can arrive there carrying something else; a
     body containing any jump now resets the environment at every label (a body with no jumps
     keeps its precision).

   ✅ per-path refinement for `AND`/`OR`/`NOT` conditions landed (2026-08): "A AND B" being true
   refines through both halves and "A OR B" being false through neither, each guarded by a
   truth-value check so PB's *bitwise* `x AND 3` is never mistaken for a conjunction; and a
   refinement now starts from the variable's own type range, so a one-sided `IF x% <= 5` yields
   the usable `[-32768, 5]` instead of an unbounded interval.

   **Three domains, not one** (2026-08). An interval is only one way to be ignorant about a value,
   and the cheapest facts often live elsewhere:

   | Domain | Knows | The question only it answers |
   |---|---|---|
   | `Interval` | `[lo, hi]` | `x MOD 2` is never 2 |
   | `KnownBits` | which bits are always 1 / always 0 | `(x \ 2) * 2` is never 1 - it spans nearly the whole type, but its low bit is always 0; `x AND 12` is never 5 |
   | `Congruence` | `v = r (mod m)` | `x * 10` is never 25 - divisibility by a non-power-of-two |

   `ValueFacts` carries all three and every consumer asks whichever one settles its question;
   `ValueFacts.Allows(candidate)` is the common query, and an equality against a constant folds as
   soon as ANY domain excludes it. The transfer functions cover `+ - *`, `AND OR XOR NOT`, the
   shifts, and `\`/`MOD` by a constant, with the joins that a branch merge and a loop fixpoint need.

   Two properties make the extra domains cheap to trust. Bit facts **survive two's-complement
   wrapping** - wrapping is arithmetic modulo 2^n, which leaves the low n bits exactly where they
   were - so unlike a range they need no dialect-dependent exactness proof, only narrowing to the
   type's width. Congruences survive it only when the modulus is a power of two, and are dropped
   with the range otherwise.

   **The accumulate-over-an-array loop, instruction by instruction** (2026-08). The bar for the
   optimizer is that hand-written assembly should have nothing left to improve. `s = s + a(i)` -
   the commonest loop in any BASIC program - was five instructions away from that, and each gap
   was a separate mechanism:

   | Was | Now | Why |
   |---|---|---|
   | `IMUL AX,AX,2` to scale the subscript | `SHL AX,1` | ~21 cycles vs 2 - and `IMUL r,r,imm` is an **80186** instruction, which an 8086 target does not have |
   | `PUSH AX` … `POP AX` around the store | nothing | the target is a plain variable; nothing between them could clobber AX |
   | `MOV BX,AX / MOV AX,[BX+d] / MOV BX,AX / POP AX / ADD AX,BX` | `ADD AX,[BX+d]` | the element address goes into BX first, then the left operand loads, then one memory-operand ALU op |
   | counter reloaded and stored every iteration | counter in SI | an element read from a plain static array only uses AX and BX, so the index registers survive it - `SiCleanExpression` now knows that |

   The body went from ten instructions to six, with no memory traffic except the array element
   itself, and the accumulator resident in DI alongside the counter in SI. Where induction-variable
   strength reduction applies (a loop whose body is just `x = a(i)`) it is now tried *first*,
   because stepping a pointer removes the scale entirely where a resident counter still has to
   compute the address from it. Pinned by `AccumulateOverArrayIsHandQuality`, which asserts the
   absence of the multiply and the push/pop pair and the presence of the fused `ADD AX,[BX+disp]`.

   That last gap is now closed too: `TryEmitResidentReadModifyWrite` targets the resident register
   directly, so `acc = acc + a(i)` emits `ADD DI,[BX]` rather than loading DI into AX, adding, and
   copying back. The element pointer lives in BX for the whole loop (stepped `ADD BX,2`, never
   rebuilt from the counter), the counter in SI, the accumulator in DI - the body is exactly
   `CMP SI,[limit] / JG done / ADD DI,[BX] / ADD BX,2 / ADD SI,1 / JMP top`, which is what a person
   would write by hand.

   **Facts remove operations, not just branches** (2026-08). Once a value's facts are known, some
   operations on it are provably nothing at all, and `TryEmitFactRedundantOp` drops them:
   - an **identity**: `x AND 255` when the bits already prove the high byte clear, `x OR 1` when
     bit 0 is already set, `x XOR z` when z is a provable zero, `x MOD k` when the range already
     lies inside `[0,k)` - only the operand is emitted. Neither side has to be a literal: the mask
     may be any expression whose bits are known (`m% = n% OR 255` is not a constant, yet its low
     byte is provably all ones), and the bitwise operators are symmetric, so either side may be
     the one that disappears;
   - a **constant result**: `(x * 4) AND 3` is always zero because the low two bits are, and
     `(x * 10) MOD 5` is always zero because the congruence proves the multiple - the operand is
     still evaluated (it may call a FUNCTION) and its value discarded.

   The second kind is where the congruence domain earns its place: no interval and no bit pattern
   can see that a multiple of ten is also a multiple of five.

   **Facts remove a whole FPU round-trip** (2026-08). PB promotes an integer multiply to floating
   point, so `p& = a% * b%` normally pays `FILD` each operand / `FMUL` / `FISTP` - the FPU is the
   only place a 16×16 product that might exceed 32 bits can be formed exactly. But when the operand
   *ranges* prove the product fits int32, no overflow is possible, the promoted Double holds the
   value exactly (a sub-2³¹ result is far inside the 2⁵³ mantissa), and the native 32-bit `IMUL`
   gives the identical result. `ModularTreeBits` now counts each leaf by the *tighter* of its type
   width and its proven range (`RangeBits`), so `(i% AND 255) * (j% AND 255)` - each operand ≤ 255,
   product ≤ 65025 - demotes off the x87 entirely where the bare types (31 + 31 bits) would have
   kept it there. This is the multiply half of the LONG model whose add/subtract half is the native
   wrap documented in `docs/QUIRKS.md`; both were verified byte-identical against genuine PBC 3.50.
   Pinned by `BoundedMultiplyStaysOffTheFpu`.

   The side that disappears is never simply deleted - it must be *discardable*, meaning a plain
   variable read or a compile-time constant. Anything else could call a FUNCTION, or index an
   array whose bounds check is part of what the program is observed to do under `$ERROR BOUNDS`.
   `FactsOf` likewise never fails: an operand nothing is known about yields the lattice's top
   element rather than aborting the query, because an operation can create a fact its operands do
   not have - `x AND 15` is bounded to the low nibble however unknown `x` is.

   Still to do: **storage narrowing** (a value whose facts prove it fits a narrower type is
   *stored* as one, converting only at the boundaries). The analysis half is already here - the
   facts give the narrowest width a value needs - but note where the decision belongs: narrowing
   is a fact the OPTIMIZER proves, while the machine width stays the EMITTER's choice. On x86-16
   that choice is deliberately "don't": a byte slot saves one byte of data and no cycles, since
   the 8086's byte ALU is no faster than its word ALU and partial registers cost more than they
   save. The same fact on a target with cheap byte operations, or on the C back end where a
   narrower type is free, should be taken up - which is exactly why it belongs in the shared
   analysis rather than in the x86 emitter.

11. **O13 promotion lowering, 32-bit form.** ✅ done (2026-08). PB 2.0+ computes `+`, `-` and `*`
    over integral operands in floating point, so `total& = total& + delta&` was lowering to
    `FILD` / the x87 op / `FISTP` plus a memory staging cell at each end - eleven instructions and
    two round-trips for what the integer ALU does in two. The 16-bit form of this pass existed;
    the 32-bit one did not.

    The subtlety is that the two widths do not store the same way. Storing a float to a 1- or
    2-byte integral **wraps**, so there the only question is whether the x87 held the value
    exactly (its 64-bit mantissa - a budget the tree walk now checks explicitly, which also closed
    a latent hole where a deep enough product could exceed it). Storing one to a **4-byte**
    integral does **not** wrap: an out-of-range value comes back as the x87's integer-indefinite
    pattern `8000_0000h`. So the 32-bit form fires when the value provably cannot leave the
    destination's range - and, for the one shape worth rescuing anyway, a single `+`/`-` over
    exactly-representable operands, it emits the operation plus a three-instruction guard, since
    the ALU's overflow flag says precisely when the true 33-bit result left the range. Battery
    `tests/diff/DIFF113.BAS`, scenario `LongArithmeticStaysOffTheFpu`.

    The same store semantics had to be taught to constant folding: SCCP was folding a promoted
    expression and *wrapping* it to the destination, so `--optimize` printed `-2` where the
    faithful build printed `-2147483648`. `StoreFoldedPromoted` fixes that - an optimizer that
    changes a program's output is not an optimization.
10. **C1 full 32-bit representation**, **C3 x87 scheduling**, **R1/R2 fast
    video** (needs a screen-capture oracle), **S3 link-time tail merge** - as
    in the matrix.

Always-true safety bar for all of the above: byte-identical observable output
to genuine PBC 3.50 under the full differential harness; `$OPTIMIZE OFF`
reproduces today's codegen exactly. Run headless (DOSBox on Xvfb `:99`).

## Baseline (measured today, default codegen)

| Metric                              | Today                                                                             | pb36 target                                             | Stretch                                                            |
| ----------------------------------- | --------------------------------------------------------------------------------- | ------------------------------------------------------- | ------------------------------------------------------------------ |
| `PRINT "Hello, World!"` EXE on disk | **14 254 bytes** (full runtime always linked; 10 429 before the latest runtime growth) | ≤ 512 bytes via IR/x86-16 plus runtime trimming | P7 reintroduced as an IR/machine transformation |
| Resident memory of that hello world | ≈ **192 KiB** (64 KiB main segment + 2×64 KiB string/array heaps always reserved) | ≤ 4 KiB                                                 | header-exact (MinAlloc = actual use)                               |
| Static runtime data always in image | ≥ 2 KiB string descriptor table (512×4) + buffers                                 | 0 bytes unless strings used                             | —                                                                  |
| LONG add in a loop                  | DX:AX pair ops (4+ instructions)                                                  | 1× 32-bit `ADD EAX, …` under `$CPU 80386`               | register-cached, loop-invariant hoisted                            |
| 64 KiB memory fill                  | `REP STOSB`/`STOSW` byte/word-wide                                                | `REP STOSD` (≈4×) under `$CPU 80386`, aligned head/tail | unrolled + cache-line aligned under `$CPU 80486`                   |

## Architecture: a real optimization pipeline

This was the plan when statements were still emitted directly to the assembler.
It is now built as `IrLowering` → `IrMiddleEndPipeline` → the x86-16 back end
(`docs/PIPELINE.md` has the current pass order); the sketch as planned:

```
Binder → SSA construction → [SCCP const-prop] → [Range analysis / narrowing]
       → [GVN] → [Alias / memory SSA] → [LICM + sink] → [Strength reduce]
       → [Inline + IPCP] → [Unroll / Duff] → [If-convert] → [TCO]
       → [Register allocate + coalesce] → Emitter → [Peephole] → [Align]
       → [Runtime trim] → [Layout/BSS] → MZ/COM writer
```

The mid-level passes operate on a typed SSA IR lowered from the bound model
(every assignment creates a version; PHIs at joins), which is what makes the
whole-program reasoning below tractable — the same representation family a
modern C++/LLVM pipeline uses, adapted to PB's wrap-and-error semantics.

`$OPTIMIZE OFF` bypasses the optimizing passes (the middle end runs only
`IrMiddleEndPipeline.Legalize`) — that is the pb35-compatibility escape hatch and the differential
control: every pass must keep all suites byte-identical in *output*.

## Pillar 1 — size: pay only for what you use (Must)

- **P1 Runtime trimming.** The assembler knows every label and fixup; emit the
  runtime as a reachability-closed set seeded from the labels generated code
  actually references. Hello world keeps `rt_print_str`, `rt_print_nl`,
  `rt_exit` — not the string heap, file table, x87 formatter or array engine.
  Gate: per-golden size regression tests + all suites green.
- **P2 Data-on-demand.** String descriptor table, capture buffer, file table,
  REG block, DATA pool: emitted only when the trimmed runtime references them;
  sizes become tunables next to `$STRING`. The descriptor table of a self-contained image
  already sits behind it, sized at link time (#955, `docs/BACKENDS.md`).
- **P3 BSS instead of image bytes.** Zero-initialized data (variable slots,
  tables) moves behind the image via MZ `MinAlloc` instead of being written as
  zero bytes into the EXE — costless on disk, zeroed by the entry stub.
- **P4 Right-sized memory footprint.** The 64-KiB-main + 2×64-KiB-heap layout
  becomes demand-driven: no string usage → no string segment; `$STACK` honored
  downward; MinAlloc computed from actual use instead of the fixed worst case.
- **P5 `.COM` output (`$COMPILE COM`).** Tiny model (CS=DS=SS, org 100h, no
  header, no relocations) for utilities — a trimmed hello world is the DOS
  classic `MOV AH,9 / MOV DX,msg / INT 21h / RET` ≈ 25–40 bytes.
- **P6 Header & padding squeeze.** Minimal MZ header (0x20 paragraph-aligned),
  no padding between trimmed sections, literal deduplication (exists) extended
  to cross-procedure tail-merging of identical code sequences.
- **P7 Intrinsic lowering of trivial I/O.** Pattern-match whole-program shapes
  in target-independent IR, then select the compact DOS write and exit through
  the ordinary x86-16 machine pipeline. The transform must stop the moment
  column state, zones, `USING`, redirection, error handling or a non-literal
  operand can change the observable result. A direct artifact-byte shortcut is
  not an implementation of this item.

## Pillar 2 — speed: compiler optimizations (Must)

- **O1 Constant propagation + folding** beyond equates (the `ConstantFolder`
  exists): variable-free expressions, single-assignment locals within a basic
  block, `IF` with constant conditions drops dead arms (the preprocessor
  already drops `$IF` regions).
- **O2 Dead-code & dead-store elimination.** Unreachable statements after
  `GOTO`/`EXIT`/`END`, stores to never-read temporaries (the stack-machine
  pattern produces many provably dead push/pop pairs).
- **O3 Common subexpression elimination** within a basic block — the SVGA
  corpus recomputes `y * 320 + x`-style addresses constantly. *(implemented, first
  in the retired `CodeGen/OptCommonSubexpr` pass, now global value numbering in
  `Ir/Passes/Gvn.cs`)* The original pre-pass marks pure integer subexpression
  trees that recur within a straight-line run; the first occurrence computes
  into a frame slot, the rest reload it. Two emission contexts are cached
  separately: genuinely integer-typed trees (LONG/DWORD/comparison) through
  the normal emitter, and the SINGLE-promoted modular-int16 trees (the
  `y*320+x` graphics case, computed on the 16-bit ALU) through
  `EmitModularInt16`. Soundness: a reload only ever follows a define from
  identical inputs with no intervening write or barrier, so any $ERROR trap
  the define would raise fires exactly where the un-CSE'd first occurrence
  would. Block-local: every call/branch/label/loop/POKE clears the cache, a
  scalar write invalidates the slots reading it; modular CSE is disabled when
  `$ERROR NUMERIC/OVERFLOW/ALL` is active (matching the emission gate).
  Oracle battery: `tests/diff/DIFF33.BAS`.
- **O4 Strength reduction & LEA multiply-add.** `* 2^n` → `SHL`; `\ 2^n` →
  `SAR` with PB-truncation fix-up; `MOD 2^n` → `AND`; loop induction
  variables (array pointers stepped by element size instead of re-indexed
  each iteration). Integer **multiply-add fuses into `LEA`**: even on 8086,
  `a + b + const` is one `LEA AX,[BX+SI+const]`; under 386 the scaled forms
  make `x*2+y`, `x*4+y`, `x*8+y` single instructions and `x*3`, `x*5`, `x*9`
  one `LEA EAX,[EAX+EAX*n]` — chains cover `*320` (`LEA` ×5, `SHL` 6) and
  the corpus's `y*320+x` pixel addressing in two flag-free instructions that
  also leave the operands intact for CSE reuse.
- **O5 Register allocation.** Hot 16-bit locals cached in SI/DI (today every
  local is a memory cell); FOR counters live in a register across bodies free
  of CALL/GOSUB; spills proven safe by the corpus gate.
- **O6 Procedure inlining.** `$OPTIMIZE INLINE` plus automatic inlining of
  small leaf SUB/FUNCTIONs (no STATIC, no ON ERROR, no GOSUB): parameters map
  to argument places, eliminating frame setup and BYREF indirection.
- **O7 Loop unrolling.** Constant-trip FOR loops unroll fully below a size
  budget or by factor 2/4 (`$OPTIMIZE UNROLL n`). Variable-trip loops unroll
  with a **Duff's-device entry** in the emitted assembler: the body repeats N
  times and execution enters the chain at offset `count MOD N` via a computed
  jump, so no scalar prologue loop is needed — profitable for strided or
  structured bodies that `REP` string ops cannot express (planar masks,
  per-element transforms). Must preserve the PB increment-then-test counter
  end value (QUIRK 2.28) — the counter cell holds the same final (possibly
  wrapped) value afterwards.
- **O8 Peephole + jump threading.** `MOV AX,0` → `XOR AX,AX` (flags-dead),
  push/pop elision, store/reload forwarding, jump-to-jump collapse,
  fallthrough inversion, `CMP x,0` → `TEST x,x`.
  - ✅ **Branch fusion.** PB's truth value is -1/0, but when a comparison *is* the whole
    condition of an `IF`/`ELSEIF`/`WHILE`/`UNTIL`/ternary, nothing ever reads that value:
    the CMP's own flags drive the branch, and `MOV AX,-1 / Jcc / MOV AX,0` plus the
    `TEST AX,AX` consuming it - five instructions, in the shape almost every conditional
    has - are gone. Armed for one node and matched by **identity**, so a comparison nested
    inside a larger expression, or emitted from an inlined callee body, is never mistaken
    for the condition itself; the arming site falls back to the value path whenever the
    fusion did not fire (a folded or strength-reduced comparison, say). Battery scenario
    `ComparisonBranchesOnItsOwnFlags`.
  - ✅ **Short-circuit AND/OR of comparisons.** `IF x>0 AND x<100` was materializing each
    comparison as -1/0, bitwise-ANDing them and testing the result - four instructions of
    truth-value machinery per operand plus a PUSH/POP to stage the two. When the whole
    condition of an `IF`/`WHILE`/`UNTIL`/ternary is an `AND`/`OR`/`NOT` tree of comparisons over
    **pure** operands, it now short-circuits into branches: `CMP x,0 / JLE else / CMP x,100 /
    JGE else`, exactly hand-written. PB's `AND`/`OR` are bitwise, but over comparison results
    (always -1 or 0) they equal the logical operators, and `IsPure` (no calls, no array index a
    `$ERROR BOUNDS` trap could raise, no intrinsics) guarantees skipping the second operand
    changes nothing observable - so `IF x AND 3` (a real bitwise mask) never qualifies, only a
    tree of comparisons does. `NOT` inverts the branch sense rather than materializing a value.
    Oracle-verified byte-identical (`IF x>0 AND x<100`, triple `OR`, `NOT(AND)`); battery scenario
    `AndOrConditionShortCircuits`.
  - ✅ **Constant stores.** `x = <integral constant>` into a cell whose address costs no code
    writes the immediate (`MOV WORD PTR [x],7`) instead of staging it through the accumulator.
    The stored bits are the ones the load-convert-store path would leave: `StoreFoldedPromoted`
    wraps for a 1/2-byte target and takes the x87's integer-indefinite pattern for a 4-byte
    signed one that cannot hold the value. This also takes `m% = -32768` off the FPU entirely -
    the literal is LONG and the negation is float-promoted, so the plain path drove it through
    `FILD / FCHS / FISTP`. A conversion that could trap keeps the ordinary path under
    `$ERROR NUMERIC/OVERFLOW`. Battery scenario `ConstantStoredAsImmediate`.
  - ✅ **Redundant-load elimination** (`Asm/Assembler.LoadForward.cs`). `MOV [BP-8],AX … MOV
    AX,[BP-8]` leaves AX already holding the value, so the reload is dead - the last thing
    standing between the emitted code and a hand-written one wherever a value passes through a
    frame slot (a CSE define feeding its use, a spill feeding its reload). Deliberately narrow,
    because a mistake here is a miscompile: only `MOV r16,[BP+d]` against `MOV [BP+d],r16` with
    the same register and displacement (BP-relative cells are SS-relative, so unlike a `[label]`
    cell no intervening segment load can re-point them), only across an unbroken chain of
    recorded, byte-adjacent instructions (a gap means a call or inline asm sat between them),
    only with no bound label in between - something could branch in and reach the load without
    having run the store - and never past a write to the register or a store that may alias the
    cell. Conditional jumps are recorded as reading the flags and clobbering nothing, so the pass
    sees through them: reaching the load in a branch's fall-through path IS reaching it from the
    store once no label can enter the range. It runs before the scheduler, whose window
    permutation would invalidate the very records it reads. Battery scenario
    `MaxScanReadsEachElementOnce`, plus `Asm/LoadForwardingTests` for each case it must decline.
  - ✅ **Cross-block CSE now registers the IF condition.** The condition is evaluated
    unconditionally and dominates every arm, so its subexpressions cache like any others - which
    is what makes the max-scan idiom `IF a(i) > m THEN m = a(i)` read the element once. Only the
    first condition qualifies: an ELSEIF's runs only when the preceding ones were false.
  - ✅ **Short-jump relaxation on every optimized image** (was `$OPTIMIZE SIZE` only). A
    forward branch is emitted near only because its target was still unbound; the short form
    is smaller and easier on the 8086's 4-byte prefetch queue, and the near form it replaces
    (`0F 8x rel16`) is an 80386 encoding - on the 8086 this compiler targets, that `0F` byte
    is `POP CS`. A `JMP` to the very next instruction (the arm-closing jump of an `IF` with
    no `ELSE`) is removed outright.
- **O9 String-temp economy.** Reuse handles across expression nodes instead of
  alloc/free per node; fold literal concatenation runs at compile time
  (feeding the O11 overlap packer); `LEN`/`MID$`/`LEFT$` over fixed buffers
  become constants/direct moves.

- **O10 Redundant-statement elimination.** Statements with provably
  unobservable effects disappear:
  - **Empty loops**: a FOR/DO body with no statements and no volatile reads
    reduces to its closed-form effects — the counter cell is set directly to
    the final (possibly wrapped, QUIRK 2.28) value, and an `$ERROR NUMERIC`
    overflow still raises exactly when the looped original would have.
    CAUTION: DOS-era code uses empty loops as **delay loops** — the pass is
    part of `$OPTIMIZE SPEED` only, and any TIMER/INP/PEEK access or
    `$OPTIMIZE HOT` annotation (C5) in scope keeps the loop.
  - **DEF SEG coalescing**: consecutive `DEF SEG`s with no intervening
    PEEK/POKE/PEEK$/POKE$/BLOAD/BSAVE/CALL ABSOLUTE collapse to the last;
    `DEF SEG` to the value already in effect drops entirely. Inline asm or an
    external call in between blocks the pass (either may read `rt_defseg`).
  - **Bounds-check elimination**: under `$ERROR BOUNDS`, duplicate checks of
    the same index/position in a dominating position collapse to one,
    loop-invariant checks hoist out of the loop, and checks proven in-range
    from constant bounds vanish. A check that *can* fail is observable
    behavior (error 9) — it is only deduplicated or hoisted, never dropped.
- **O11 Static-string interning with overlap.** The literal pool already
  deduplicates exact matches; pb36 packs literals into a greedy shortest
  common superstring so substrings and overlapping parts share bytes
  ("Hello, World!" also serves "World!" and "lo, W") — lengths are supplied
  at each use site, so any slice of the pool is addressable. Sound only while
  the pool stays provably read-only: escape analysis disables packing for
  literals whose storage can leak through VARPTR/STRPTR on literal-backed
  values, inline asm referencing literal labels, or BYREF/external (unit)
  calls that could write through the reference — exactly the
  pointers/asm/external-ref-call hazards. Escaping literals fall back to
  private copies.
- **O12 Float demotion ("de-floating").** PB defaults bare variables to
  SINGLE, so most DOS-era counters and flags are floats by accident. When
  whole-program analysis proves a SINGLE/DOUBLE variable only ever holds
  integral values inside INTEGER/LONG range (assignments from integer
  expressions, `+`/`-`/`*` chains with integral operands, FOR counters with
  integral bounds/STEP), re-type it silently and run it on integer registers
  — no x87 traffic, no scratch round-trips. Soundness: any `/`, fractional
  literal, EXP/SIN-class intrinsic, VARPTR/SEG escape, BYREF pass to an
  unproven callee, or DATA/READ blocks the demotion; PRINT/STR$ formatting is
  safe by construction (integral floats already print without a decimal
  point — verified against genuine PBC, QUIRKS.md).
- **O13 Silent fixed-point arithmetic.** Where float values provably carry a
  constant scale (monetary `*0.25`/`*0.01`-step chains, FOR loops with
  fractional constant STEP, interpolation accumulators), compute in scaled
  LONG fixed-point and convert at the observation boundary (PRINT/STR$/
  store-to-escaping-location). Only applied when **bit-exactness is
  provable**: power-of-two scales are always exact; decimal scales only when
  every intermediate stays within the exact-integer range of the original
  float type, otherwise the rounding of the x87 original could differ by an
  ULP and leak into PRINT output. FOR with STEP 0.25 becomes an integer
  counter with 2-bit fraction — the classic DOS demo-effect win.
- **O14 Tail-call optimization.** A CALL in tail position (last statement
  before END SUB/FUNCTION or EXIT) reuses the frame: arguments are rewritten
  in place and the call becomes a `JMP`, turning self-recursion into loops
  (PB allows recursion — deep recursions stop eating stack). Blocked when
  the frame must outlive the call: string/FLEX locals pending release, a
  BYREF argument pointing into the current frame, armed local ON ERROR
  state, or GOSUB return addresses on the stack. GOSUB+RETURN pairs in tail
  position thread to plain jumps the same way.
- **O15 Zero-cost UDT abstractions.** Escape analysis (shared with O11)
  classifies TYPE/UNION values; non-escaping ones (no VARPTR/SEG, no whole
  BYREF to unproven callees, no inline-asm reference, not in arrays/files)
  get:
  - **Scalar replacement (SROA)**: the UDT decomposes into independent field
    variables that register-allocate like plain locals — field access costs
    exactly a scalar access, the abstraction is free.
  - **Copy elision**: whole-UDT assignment between non-escaping values
    becomes per-live-field moves or nothing at all (forwarded source);
    `REP MOVS` block copies remain only for escaping values.
  - **Compare lowering**: the 3.1 whole-value `=`/`<>` memcmp becomes
    field-wise compares with early-out, which then fold further when fields
    are constant.
  - UNIONs decompose only when a single member is ever touched; LSET, FIELD
    and file GET/PUT force materialization back to the packed layout.
- **O19 Definite-assignment zero elision.** PB guarantees LOCALs start at
  0 / empty; the runtime today pays a whole-frame `REP STOSW` per invocation.
  When every local is provably assigned before any use, the fill is
  unobservable and disappears. Safety rails: dynamic STRING/FLEX handle slots
  always stay zeroed (their first assignment frees the previous handle and the
  epilogue releases them), error-handler re-entry (`ON ERROR`/`RESUME`) blocks
  the proof, and types embedding string handles never qualify. The same idea
  extends to arrays and string buffers (skip ArrAlloc zero fill when a full
  initialization loop dominates every read) — roadmap, needs the loop-fill
  pattern proof from O16's range analysis.
- **O16 Whole-program assignment tracking & value-range analysis.** Every
  assignment to every variable is tracked over SSA (constants, intervals,
  known bits, congruences `a MOD n = k`); ranges propagate through
  arithmetic, FOR bounds, and branch conditions (a `IF x% > 0` refines the
  range on each arm). What the lattice buys:
  - **Range narrowing as far as possible**: a LONG whose every reaching value
    fits 0..255 runs as a BYTE; EXT/DOUBLE collapse to SINGLE when precision
    is provably unused; cascades feed O12/O13 (de-floating, fixed-point) and
    shrink data slots, frames and spill traffic. CAUTION — PB wraps silently:
    narrowing must prove that *intermediates*, not just stored values, stay
    in range under the original type's wrap behavior, otherwise a 16-bit wrap
    would appear where 32-bit code wrapped differently (observable). With
    `$ERROR NUMERIC ON` the proof must also preserve *which* statement
    overflows first.
  - **Constant folding on steroids**: a variable assigned once (or assigned
    equal constants on all paths) folds at every use; decidable comparisons
    (`x% < 300` when x% ∈ 0..255) fold their branches, cascading into O2
    dead-code removal.
  - **Check elision**: array/string bounds checks (O10) and `$ERROR
    NUMERIC/OVERFLOW` test sites vanish where the range proves them
    redundant — never where they could fire.
- **O17 The modern pass catalog, adapted to PB.** Everything a C++/LLVM
  mid-end does that pays off at this scale, with PB-specific legality rules:
  - **SCCP** (sparse conditional constant propagation): constants and
    reachability solved together — stronger than O1's local folding.
  - ~~**GVN**~~ — **DONE**: `Ir/Passes/Gvn.cs` numbers pure computations by
    dominator-tree-scoped hashing (commutative operands canonicalized; a leader
    replaces only instructions it dominates, so the result stays valid SSA) and
    runs in the standard IR pipeline; redundant-load elimination across
    statements lives at the AST tier (cross-block CSE step 4, `DIFF69.BAS`).
    Load-GVN through memory SSA remains under the memory-SSA item below.
  - **Memory SSA / alias analysis**: loads and stores get dependency edges;
    PB's aliasing barriers are explicit and few — VARPTR/STRPTR escape,
    BYREF parameters, `@p` stores, PEEK/POKE after DEF SEG, inline asm,
    external unit calls — everything else is provably non-aliasing (better
    than C++: no arbitrary pointer arithmetic to spoil the analysis).
  - **LICM + sinking**: loop-invariant address computations and string-handle
    lookups hoist; rarely-used computations sink into their branch.
  - **Reassociation & if-conversion**: integer chains reassociate to expose
    LEA/CSE patterns; short branches become branchless `SETcc`/`SBB` idioms
    (no CMOV before Pentium Pro — stays inside the 486 gate).
  - **Loop rotation, induction-variable simplification, fusion** of adjacent
    same-trip loops over the same arrays.
  - **Iterative cleanup**: inline → SCCP → GVN → DCE rounds until fixpoint,
    LLVM-style.
- **O18 Interprocedural & ABI optimizations ("plus more").** PB-Compiler
  sees the whole program by default (units only via `$LINK` — and even then
  it links the objects itself), so it can go where separate compilation
  stops C++ compilers:
  - **IPCP**: constant arguments propagate into callees; dead parameters are
    dropped; SUBs called with one argument shape get specialized clones.
  - **Internal calling convention**: intra-module calls pass leading scalar
    args in registers (AX/BX/CX:DX) instead of pushed near pointers; BYREF
    collapses to direct access after inlining (zero-cost with O15).
  - **Leaf-frame elision**: SUBs without locals/strings/GOSUB skip the whole
    BP frame and the frame-zeroing `REP STOSW`.
  - **Segment-register allocation**: keep ES pinned to the string/array heap
    across statement runs instead of reloading per access — a register class
    LLVM never gets to play with.
  - Escape hatches stay absolute: any inline asm, CALL INTERRUPT, CODEPTR
    or external reference in scope pins the standard ABI and full frames.

- **O20 Algorithmic idiom replacement.** Beyond statement-level passes, the
  compiler recognizes whole algorithms and substitutes better ones: series
  summations fold to closed forms, constant fills become string ops, empty
  loops become their counter end value (first wave implemented, above);
  copy loops (`dst(i)=src(i)` over a range) lower to one `REP MOVSW` between
  distinct 16-bit arrays (near/far segment dance, counter end preserved);
  further idioms (MIN/MAX scan, bubble-sort shapes -> ARRAY SORT) remain
  roadmap - each gated on bit-identical observables and `$OPTIMIZE SPEED`.

## Pillar 3 — 386/486 code generation (Must)

Real mode on a 386+ executes 32-bit operations via operand/address-size
prefixes — no protected mode required. Gated by the existing `$CPU`
metastatement (`-G386`, new `-G486`):

- **C1 `$CPU 80386`: 32-bit registers wherever they pay.**
  - LONG/DWORD arithmetic in EAX/EDX: one `ADD EAX, [x]` replaces the 4-op
    DX:AX pair dance; `IMUL r32, r/m32, imm` replaces the LongMul runtime
    call; 32-bit `DIV`/`IDIV` replaces LongDiv/LongMod. ✅ **divide/modulo by a
    compile-time-constant divisor of magnitude >= 2** uses the exact hardware
    `IDIV`/`DIV` (truncate toward zero, remainder takes the dividend's sign =
    PB's `\`/`MOD`); the `>= 2` gate rules out the divide-by-zero and `MININT \ -1`
    traps, so the runtime path is dropped only where it can't trap. Battery
    `tests/diff/DIFF71.BAS`. (Variable divisors still use LongDiv/LongMod.)
  - QUAD in EDX:EAX pairs (add/sub/cmp, shifts via `SHLD`/`SHRD`) instead of
    x87 round-trips where profitable. ✅ **64-bit bitwise AND/OR/XOR/EQV/IMP**
    (`EmitQuad386Bitwise`) run inline as two 32-bit halves in EAX instead of the
    runtime `QuadAnd/..` call (bitwise can't trap); battery `tests/diff/DIFF72.BAS`.
    ✅ **64-bit SHIFT LEFT/RIGHT** by a constant count 1..31 collapse the per-bit
    loop to `SHLD`/`SHRD` across the dword halves (EAX/EDX only); counts ≥ 32 and
    rotates stay on the loop; battery `tests/diff/DIFF73.BAS`. (QUAD *arithmetic*
    add/sub/mul stay on the x87 — they match PBC's lossy >2^53 behaviour.)
  - ✅ **32-bit SHIFT/ROTATE collapse** (`EmitShiftRotate`): a LONG `SHIFT`/`ROTATE`
    statement with a compile-time-constant count in 1..31 becomes a single
    `SHL/SHR/ROL/ROR dword [cell], imm8` instead of the CX-times per-word
    RCL/RCR loop. Constant 1..31 only (the 386 masks the count to 5 bits, so
    `>= 32`/runtime counts stay on the loop); `SHIFT RIGHT` stays logical.
    Battery `tests/diff/DIFF70.BAS` (byte-identical to genuine PBC 3.50, which
    accepts `$CPU 80386`).
  - ✅ `MOVZX`/`MOVSX` **byte loads** (2026-07): a BYTE/SBYTE cell read widens in ONE
    instruction instead of the MOV+`XOR AH`/`CBW` pair. ✅ `SETcc` relational results
    (branchless −1/0) were already in. **C1 is complete for everything that pays
    without register residency**: LONG add/sub stay the 2-op ADD/ADC pair (an
    EAX form needs 4 scratch moves without residency - slower), and scaled-`LEA`
    addressing needs the 32-bit ModRM/SIB encoder; both belong to the 386
    register-allocation substrate tracked under O5's 386 tier.
  - Scaled `LEA` for array addressing — base + index*size in one instruction.
  - **DWORD-wide block primitives**: `REP MOVSD`/`STOSD`/`CMPSD` for memory
    fills, copies, UDT assignment/SWAP/compare, string assigns, array zeroing
    and the BeginFrame zero-fill — misaligned head/tail bytes handled, ≈4× on
    (✅ `REP STOSD` ERASE static-array zero-fill `tests/diff/DIFF74.BAS`; ✅ `REP
    STOSD` constant FOR-loop array fill — 16-bit value broadcast into both EAX
    halves — `tests/diff/DIFF75.BAS`)
    fills and copies.
- **C2 NEW `$CPU 80486` gate** (new `LanguageFeature.Cpu486`, `-G486`):
  - `BSWAP` for actual 32-bit endian flips (binary-record MKL$/CVL remain little-endian);
    `XADD`/`CMPXCHG` exposed to inline-asm authors.
  - **Alignment-driven layout**: procedure entries are 16-byte-aligned (reached only by
    CALL, so the NOP pad never executes), and — **implemented** — under `$CPU 80486`/`80586`
    + `$OPTIMIZE SPEED` **hot loop tops are NOP-padded to a 16-byte boundary** (`AlignLoopTop`,
    on every loop emitter: the general FOR/DO, the int16-fast FOR, every register-resident /
    array-IVSR / auto-vectorized loop). The pad runs once on the fall-through entry and is
    skipped by the back-edge, so it is **output-invariant** — better instruction-fetch and
    branch-target prefetch on a 486/Pentium, with the differential oracle still byte-identical.
    DWORD-aligning hot data slots is the remaining piece.
  - Instruction selection tuned to the 486's 1-cycle simple ops: prefer
    `MOV/ADD/INC` chains over microcoded instructions (`LOOP` → `DEC CX/JNZ`,
    avoid `XLAT`/`ENTER`/`LEAVE`) — partially beneficial on the 386 too.
- **C3 x87 scheduling.** Keep loop-invariant constants resident on the FPU
  stack across unrolled bodies; avoid `FSTSW/SAHF` stalls where comparisons
  can run on pre-truncated integer values.
- **Branch-prediction-aware layout** (implemented, by construction). The codegen lays
  branches out for the static predictor *forward-not-taken / backward-taken*: an `IF`
  emits `EmitCondition; Jz else` — a **forward** conditional whose fall-through is the
  `THEN` body, so the predicted-not-taken path is the likely (`THEN`) one — and every loop
  closes with a **backward** `JMP top`/`Jcc top` back-edge (predicted-taken, the iterating
  case). So the common path is the fall-through and loop continuation by default.
- **Inline-assembly instruction scheduling** (implemented — `InlineAsmScheduler`). A run of
  three-plus consecutive single-instruction `!` lines is reordered to **group memory and ALU
  operations** and let independent dependency chains interleave (better load/store- and ALU-port
  / U-V-pipe utilization). A conservative def/use model per line (register RAW/WAR/WAW, flags, and
  memory where any write-involving pair with possibly-aliasing operands is ordered) yields a
  dependency partial order; the result is one valid topological order, so it is **output-preserving**
  (`MOV AX,a · ADD AX,5 · MOV BX,b · ADD BX,7` → both loads, then both adds). SAFETY BY CONSTRUCTION:
  the scheduler only *decides* the order — emission stays the unchanged text assembler — and any line
  it cannot model with certainty (an unknown mnemonic, jump, label, segment/FPU/SIMD operand,
  multi-instruction line) makes the whole block non-reorderable, so it is emitted verbatim. Gated to
  pb36 + `$OPTIMIZE SPEED` with no error handler in scope (reordering must not be observable through a
  fault's resume point); verified by the 241-battery oracle (byte-identical) + scheduler unit tests +
  execution (a regrouped block computes the same result).
- **Assembler-level instruction scheduling** (implemented — `Assembler.RunSchedule`). The same
  dependency-driven list scheduler now runs on the **final byte stream** — *after* loop unrolling,
  inlining and const-folding, since it operates on the emitted instructions, downstream of every
  codegen transform. Each MOV/ALU instruction records a conservative def/use descriptor (word-register
  reads/writes — a byte half maps to its word slot — flags, and memory with direct-cell / `[BP+disp]`
  stack / unknown-indexed aliasing); the scheduler finds maximal contiguous fixup-free, label-free
  windows (any *unrecorded* instruction — a jump, CALL, the implicit-AX MUL/DIV, an FPU/SIMD op — is a
  byte gap that ends the window), builds the dependency partial order, and rewrites the window's
  instruction byte-blocks in a topological order that issues loads first (latency hiding) and clusters
  memory/ALU work. The recorded instruction set is **MOV, the ALU group, INC/DEC, NEG/NOT, the shift
  family, LEA, TEST and the two-operand IMUL** — so a shift, an increment or an address computation no
  longer splits a window; the scheduler reorders *through* them (flag-writers pin a following ADC/SBB by
  the flag dependency, LEA contributes its address-register reads, CL-count shifts read CL). The
  implicit-AX/DX MUL/DIV/IDIV and one-operand IMUL stay barriers — their hidden operands make a
  conservative model unprofitable. Permuting whole instruction blocks inside a window needs no position
  fixups (length unchanged, nothing inside referenced), so it is **output-preserving** — verified
  byte-identical across all 241 batteries with the scheduler active on every pb36 + `$OPTIMIZE SPEED`
  program. It is the optimized-standalone counterpart to the peephole (the two rewrite by recorded
  position, so they are mutually exclusive: pb36 + SPEED gets the scheduler, every other optimized
  standalone keeps the peephole). DOSBox models no pipeline/cache, so the *benefit* is unmeasurable
  here — only correctness is.
  - **Register reassignment** to break the AX-centric serialization (so independent statement chains can
    interleave across registers) is the remaining amplifier, and it is a *distinct subsystem* rather than
    a small extension of the scheduler, for two concrete reasons. (1) **Free-register proof.** Renaming a
    value's register lifetime to a free register is sound only if that target is dead across the
    lifetime; at the byte level a window is bounded by barriers where, conservatively, *every* register
    is live-out, so without an external liveness signal the only provably-free targets are registers
    *redefined later in the same window* — which never holds in the exact AX-serial code the rename is
    meant to fix. Breaking AX-serialization therefore needs **codegen-supplied liveness** (the codegen
    knows almost nothing but `SP`/`BP` and the loop-induction `SI`/`DI` is live between scalar
    statements, so `BX`/`CX`/`DX` are genuinely free) threaded into the scheduling records. (2)
    **Length-changing re-encoding.** The scalar codegen emits the accumulator short forms (`MOV AX,imm` =
    `B8`, `ADD AX,imm` = `05`); renaming `AX`→`BX` turns `ADD AX,imm` into the modrm form `81 /0` which
    is one byte longer, so a rename is *not* length-preserving and forces the window — and every label
    and fixup after it — to be re-laid-out. That makes register reassignment a re-encoding register
    allocator (codegen liveness + per-operand register-field tracking + function relayout), built and
    verified on its own, not a byte-permute tweak.

## Pillar 4 — runtime speed: drawing, text, strings (Should)

- **R1 Fast text output.** A direct-video `PRINT` path (B800h `REP MOVSW` with
  attribute bytes, software cursor, `REP MOVSD` scrolling under 386) — which
  *also* closes the documented divergence from genuine PB (QUIRKS: real PB
  prints straight to video memory). `STDOUT`/`PRINT #` keep the DOS-handle
  path; a `$OPTION` selects the console strategy so the differential harness
  keeps its file-based comparisons.
- **R2 Fast graphics primitives.** Mode 13h pixel spans as `REP STOSB`
  (`STOSD` under 386), HLINE/box fills, run-sliced Bresenham lines, planar
  EGA/VGA writes batched per plane (map mask set once per span, not per
  pixel) — feeding LINE/CIRCLE/PSET/PAINT and new blit-style primitives.
- **R3 String engine.** DWORD-wide compare/copy/fill inside
  StrCat/StrCmp/StrFill; heap free-lists to avoid compaction storms;
  two-digit-table number formatting (halves the divide-by-10 loop for
  PRINT-heavy code).
- **R4 More inline-asm intrinsics.** `! MEMCPY dst, src, n`, `! MEMSET`,
  `! ZERO var`, `! BSWAP var` (486-gated), plus named access to the runtime's
  string-manager ABI (GetStrLen etc., see DIALECTS.md) and the new fast
  primitives — so hand-tuned corpus code can stay in BASIC.

## Should (rest)

- **S1 `$OPTIMIZE SPEED|SIZE|OFF` semantics** selecting pass sets (SIZE favors
  runtime calls over inlined sequences; SPEED the opposite).
- ~~**S2 Finish the deferred 3.5 wave behind pb36 first**~~ — **DONE**: QUAD `\`/`MOD`/
  bitwise, BCD/FIX arithmetic, REDIM PRESERVE codegen for conventional arrays, and
  HUGE/VIRTUAL/EMS/XMS arrays all compile and run (execution-verified under DOSBox).
  Rank-one memory-model preservation is described in
  [PB36-LANGUAGE.md](PB36-LANGUAGE.md#memory-model-arrays-huge-virtual-ems-xms) (#597).
- ~~**S3 Link-time tail merging**~~ — **DONE** as identical-code folding (`$OPTIMIZE
  SIZE`): procedure regions with byte- and fixup-identical content (internal fixup
  targets normalized region-relative, externals by label identity) fold to one copy; the
  duplicate's entry label re-binds to the survivor, its bytes are removed, and every
  label/fixup slides via the shared cut machinery. A duplicate folds only when nothing
  outside references any of its internal labels. Runs after peephole/threading, before
  short-jump relaxation (the shorter image lets more jumps go short). Partial-suffix
  merging across non-identical procedures remains a possible refinement.

## Could

- **C4 Multi-segment code** (`$CODE SEG`) lifting the 64 KiB guard (QUIRK 2.8).
- **C5 Profile hints**: `$OPTIMIZE HOT label` forcing alignment/unrolling of
  marked loops.
- ~~**C6 UMB awareness**~~ — **DONE** for the DOS-48h array heap: on DOS 5+ the
  optimized standalone entry stub links UMBs and sets the first-fit-high-then-low
  allocation strategy (previous link/strategy saved and restored at exit - they are
  GLOBAL DOS state), so HUGE arrays that fit land in upper memory and free
  conventional; oversized blocks fall back low automatically. XMS-backed arrays are
  the existing `DIM XMS` class.
- ~~**C7 Pointer-arithmetic sugar**~~ — **DONE** as the scaled operators `p +* n` / `p -* n`
  ([PB36-LANGUAGE.md](PB36-LANGUAGE.md#scaled-pointer-arithmetic)); raw `p + n` stays unscaled.

## Won't (out of scope for 3.6)

- Protected mode/DPMI, Windows targets (REQUIREMENTS W1).
- Pentium-specific scheduling (U/V pairing, AGI avoidance) — nothing past the
  486 gate.
- Source-level incompatibilities with 3.5 — pb36 never *removes* or changes
  the meaning of an accepted 3.5 construct.

## Verification strategy

1. Every pass and fast path lands behind `--dialect pb36` (or
   `$OPTIMIZE`/`$CPU`) and runs the **complete existing gate**: full NUnit
   suite, 17 goldens, TESTLIB batteries, all differential batteries — outputs
   stay byte-identical to genuine PBC 3.50, because optimizations may change
   time, size and memory only. `$OPTIMIZE OFF` must reproduce today's images
   bit-for-bit.
2. **Size gates**: per-golden EXE-size budgets become regression tests (hello
   world ≤ 512 bytes, …); resident-memory checks scripted via DOSBox `MEM`.
3. **Speed gates**: cycle batteries (TIMER-bracketed fills, loops, PRINT
   storms) in the `Performance` category — advisory in CI, never
   merge-blocking (house rule).
4. **CPU gates**: 386/486 batteries run with DOSBox `cputype=386/486`, plus a
   guard battery proving 8086-mode images contain no gated opcodes (the
   assembler knows per-instruction CPU levels).
5. New surface (R4 intrinsics, S2 completions) gets NUnit + golden batteries;
   where genuine PB has the feature, differential batteries pin the behavior.
6. **Elimination-pass safety batteries**: empty-loop removal is pinned by
   counter-end-value and `$ERROR NUMERIC` batteries (the closed-form result
   must equal the looped result, including wrap); DEF SEG coalescing by
   PEEK/POKE interleavings; bounds-check passes by error-9 batteries; O11
   interning by a battery that takes STRPTR of literal-backed strings and
   mutates via MID$ — the packer must have backed off for those literals.
7. **Re-typing safety batteries**: O12/O13 are pinned by PRINT/STR$
   formatting storms over demoted variables (must match the x87 originals
   byte-for-byte, incl. the integral-float no-decimal-point rule), boundary
   values at the INTEGER/LONG demotion limits, and ULP probes for fixed-point
   scales; O14 by deep-recursion stack-depth tests plus ON ERROR/string-local
   blockers; O15 by UDT batteries mixing escaping and non-escaping values
   (VARPTR'd twin must stay packed while the SROA'd twin behaves identically).
8. **Range-analysis batteries** (O16-O18): wrap-semantics probes at every
   narrowing boundary (values driven exactly to ±1 of each proof limit; the
   narrowed program must wrap/raise exactly like the wide original under both
   `$ERROR NUMERIC` settings), alias stress tests (VARPTR/`@p`/POKE
   interleavings must block the load elimination they touch), and IPO twins
   (a SUB called both internally and via CODEPTR must keep its standard-ABI
   entry while the specialized clone serves the direct calls).
