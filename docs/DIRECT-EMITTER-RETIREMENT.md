# Direct-emitter retirement

## Production route status

**Retirement is complete** (see [Completion](#completion) at the end). There is one code generator:

```text
source -> parser/binder -> HIR -> MIR -> SSA -> optimized SSA -> Low IR
       -> x86-16 selection/scheduling/allocation -> MachineEmitter -> assembler/linker
```

Routing through the IR back end is mandatory. A procedure body the back end declines is a compile
error ("routing is mandatory and 'X' was not taken by the x86-16 back end: <reason>"), never a fallback.
There is no routing selector left: `CodeGenerator.UseExperimentalBackend` and `RequireBackend` are gone,
`pbc` rejects `--x-backend`, `--no-x-backend` and `--x-backend-strict` as retired controls, and the
`PBC_X_BACKEND*` environment variables do nothing. Executable semantics pass through exactly one
optimizer, `IrMiddleEndPipeline`.

The boundaries are executable contracts, not labels in this document. Production advances the
module through `OptimizedSsa` and `IrLowIrLegalization` before target selection. Every emitted source
or generated body is recorded only after `X86ProductionEmitter` consumes its allocated machine
product. The former `DosTrivialImage` fast path was removed because it returned hand-authored x86
bytes after routing had been measured but before that machine product was emitted.

The retirement proof is held by tests with different failure modes:

- `IrOnlyProductionPipelineTests` requires executable, COM and PBU bodies to reach verified Low IR
  and to be emitted from their x86-16 machine products.
- `ProductionBackendRetirementTests` rejects every retired syntax-emitter source file, the raw-byte
  shortcut, legacy routing properties and command-line selectors.
- `DialectBatteryTests` sends every statement form accepted by each of the nineteen declared
  dialects through verified Low IR and x86-16 selection, scheduling and allocation.
- `StatementSurfaceCensusTests` compiles the complete PB 3.6 reference surface through DOS emission,
  while `BackendCoverageTests` and `MandatoryRoutingTests` reject corpus declines.
- `BackendRuntimeCallTests` checks that every runtime ABI row resolves to a routine the DOS runtime
  actually defines.

`PowerBasic35Emitter`, `CEmitter` and `LlvmEmitter` are explicit source/hosted output targets. None is
a DOS production fallback; the PB 3.5 class renders BASIC source and does not emit machine code.

What stays in `CodeGen/CodeGenerator*.cs` is the whole-program DOS infrastructure the back end is
driven from: image and data layout, runtime selection and trimming, OMF/PBU/PBL linking, labels,
literal pools, inline assembly and executable construction.

The sections below are the record of how the removal was gated and measured; their numbers and
present-tense statements describe the state at the time each was written.

## Removal gates

All gates below must be green in both optimized and `--no-optimize` modes before the direct emitter is removed.

### 1. No semantic fallback

Every source body accepted by the DOS compiler must either lower and select through the IR path or produce the same front-end diagnostic it produced before. `BackendDeclines` must be empty for every non-external body in the declarative routing gate and in the corpus.

A row leaves this list only when a focused routing test also executes the routed image and proves observable equivalence.

### How to measure it, and what it says today

There is no test that answers the gate — `MandatoryRoutingTests` asks it of `tests/diff` only, and the corpus tally is a shell loop nobody runs by accident. Both are needed, and they say different things:

```bash
# the corpus: real programs, with no fallback available
for f in ../PB-SvgaLibrary/tests/*.BAS; do
  PBC_X_BACKEND_STRICT=1 dotnet run --project pbc -c Release -- \
    --dialect pb36 -I ../PB-SvgaLibrary "$f" -o /tmp/probe.EXE
done

# the language: the compiler's own suite, likewise
PBC_X_BACKEND_STRICT=1 dotnet test PowerBasic.Compiler.Tests -c Release --filter "Category!=Performance"
```

Routing is now mandatory in every build, so the `PBC_X_BACKEND_STRICT=1` prefix does nothing and the
same commands work without it.

**Gate 1 is met.** The corpus has **no routing declines**, from 127; the suite has **no failing tests** with routing mandatory, from 337. A third measurement was added along the way, because the first two together still missed things: `Compile_GivenEveryStatementForm` compiles every statement form the language has through the mandatory IR/x86-16 path, and it is at **300 of 300**, including both `FILES` spellings.

```text
corpus (31 suites)        0 routing declines
suite (strict)            0 failing of 6564
statement census        300/300
golden battery          568 pass / 0 fail / 0 skip
round-trip              284 pass / 0 fail
```

The corpus's two non-routing declines are expected and are not gate-1 rows: `SVGA.BAS` needs `SVGAENG.SUB`, which the test harness synthesizes rather than keeping on disk, and `VESA.BAS` is the suite genuine PBC 3.50 rejects too.

**What the three measurements caught that the others could not.** The corpus is real graphics programs, so it exercises the constructs someone actually wrote; the suite is the language as the tests use it; and the census is the language as the *grammar* defines it, which is the only one of the three that noticed `BEEP`, `SOUND`, `SHELL`, `NAME`, `WAIT`, `SLEEP`, `STDOUT`, `STDIN`, `PALETTE`, `VIEW`, `WINDOW`, `TIMER ON` and twenty more had no lowering at all. It read 259/299 the first time it was asked under strict routing, against a suite that was already down to 19 failures.

**And none of the three catches everything.** `END n` threw its exit code away on the routed path — `END 3` exited 3 directly and 0 routed, on the DEFAULT path — while all of the above were green, because the differential harness compares `RESULT.TXT` and a program's exit code is not in it. `END` inside a procedure declined at the same time, and the census has no row for it because it measures statement FORMS in isolation. Both were found by probing what the code does rather than by reading what it claims.

The historical list below is kept as written; it is the record of how the 49 came down.

Read the two together before estimating. A corpus row is usually one procedure counted once per suite that includes it, and the `.dyn.g.*` "no addressable cell" rows are **cascade** — `SharedDynArrayUsersRouteTogether` hands a shared dynamic array's descriptor back to the direct emitter the moment one user of it is not routed, so a single procedure that cannot lower denies the routed side every array its file touches. One GIF header field was holding nine procedures.

The suite's list, largest first. A row counts DECLINE MESSAGES rather than tests — one failing test usually reports the same reason for every procedure in its program, so the counts are roughly double the tests behind them:

| declines | first decline |
|---:|---|
| 33 | `allocation: inline asm: DI is set by one ! statement and read by a later one, and an instruction between them destroys it` |
| 24 | `lowering: delegate value of type ProcPtrType` (a delegate produced by a FUNCTION, which returns eight bytes) |
| 14 | `lowering: unsupported string expression: NameExpr` |
| 10 | `lowering: the IR module has no defined function of this name` |
| 8 | `selection: operand: IrCast has no register`, `lowering: far pointer passed BYREF to a near parameter` |
| 6 | `lowering: a capturing lambda's closure environment` |
| 4 | `! block writes BP or SP`, `WideIntType`, `RequireStmt`, `LOGN`, `EXPN`, a UDT value, a delegate RESULT type, a value live across a full-register clobber |
| 2 each | `IrBinary has no register`, `SExt i8 -> i16`, `VARSEG` of a HUGE element, `SubDecl`/`FunctionDecl` as statements, `ResourceStmt`, `INSTAT`, `FRE`, `ERRCLEAR`, `ERDEV`, and a dozen more |

Nothing on that list is known to be impossible; most are constructs the lowering has no case for yet. The `allocation:` rows and the `selection: operand:` rows are the exceptions worth reading first, because those are back-end limits rather than missing surface — and the largest row is now one of them.

Two of the remaining groups are ABI work rather than surface. A **capturing** closure reads its outer locals through the environment pointer that arrives in `BX:CX`, at displacements the direct emitter's frame layout decides; the routed back end lays out its own frames and has no prologue that receives those registers, so closing it means closure conversion (the captured locals moved into a record both sides address the same way) plus a closure entry sequence. A delegate **returned** by a FUNCTION is the same eight bytes crossing the other way, which the result ABI has no shape for.

Closed so far:

- CDECL/STDCALL procedure definitions — the selector already emitted right-to-left stack arguments; definition-side routing takes `LayoutFrame`'s matching offsets, and CDECL emits a bare `RET` because its caller owns cleanup while STDCALL keeps `RET n`. Proven by `BackendStackConventionRoutingTests`, which executes routed against direct in both optimizer modes, and by the recursive convention case in `CallingConventionTests`.
- BYREF record parameters — a record crosses the call as one near pointer and its layout never crosses the boundary, so member uses lower to ordinary typed GEP/load/store against the caller's storage. Proven by `BackendRecordParameterRoutingTests`, which covers member offsets and write-back through the pointer.
- BYVAL record parameters (#595) — **Must**: a BASIC/PASCAL procedure with a body in the module receives a near record address and copies exactly the declared record size into invocation-local storage before executing its body. The caller's record must remain unchanged by writes to that copy, including writes through a forwarded BYREF parameter. **Should**: mixed scalar and record parameters retain their order, and odd-sized records are copied without losing the last byte. **Could**: extend coverage to other address classes after their transport is modelled. **Won't**: claim a foreign/externally declared aggregate ABI or historical PBC 3.50 compatibility without an oracle. The near-pointer copy-in contract is the existing IR representation, not a claim that the original compiler uses that stack layout. The [PB/DOS FAQ](https://www.pbhq.com/pbfaq/english/pbfaq01.html) documents BYVAL pointer arguments, not BYVAL record values; PBC 3.50 acceptance remains to be verified.
  - Given a record with distinct member values, when a non-inlined SUB or FUNCTION receives it BYVAL and changes its members, then the procedure observes the incoming values and its own writes, while the caller still observes the original values, with optimization enabled or disabled.
  - Given a BYVAL record and a BYREF record naming the same caller storage, when the procedure mutates either parameter, then the private copy and caller storage remain distinct.
  - Given an externally declared BYVAL record parameter, when routing checks its ABI, then it declines rather than assuming the private copy-in convention.
- EXT procedure ABI — the complete parameter/result ABI is now represented on the routed path. A BYVAL EXT argument is staged at its declared ten-byte width with `FSTP TBYTE` and pushed as five words from high to low; the callee addresses that caller-owned argument through a TBYTE `ParamCell`; and an EXT result leaves the function in ST(0). This is the same representation already used by the direct emitter, so no conversion format or second calling convention is introduced. `BackendExtendedParameterRoutingTests` executes two ten-byte parameters plus an EXT result against the direct path in both optimizer modes; the selector's stack-call pusher now closes the former call-side gap as well.
- BYTE procedure ABI — BYTE/SBYTE retain PowerBASIC's word-sized call slot while the value itself is the low byte. Routed calls materialize that word before `PUSH`, routed definitions read the same slot, and byte FUNCTION results cross in AL. The routing gate uses 200 rather than a tiny value so unsigned BYTE semantics are observable rather than accidentally identical to INTEGER.
- QUAD procedure ABI — a BYVAL QUAD remains eight signed-integer bytes on the stack and is copied into the routed backend's existing qword SSA cell on first use. Calls push the four words high-to-low. PowerBASIC's QUAD result channel is x87 ST(0), so routed returns use `FILD qword` and routed callers immediately recover the integer with `FISTP qword`; every signed 64-bit integer is exact in the x87 extended significand.
- BYVAL FIX procedure parameters — FIX crosses the stack as the raw scaled signed i64 cell already used by routed FIX storage, not as an IEEE value. The callee performs the ordinary `rt_fix_down` read conversion, so the runtime-owned scale remains authoritative. `BackendFixBcdTests.Route_GivenByValFixParameter_ThenTheScaledQwordCrossesTheProcedureBoundary` sets `pbvFixDigits = 4`, observes `2.4692`, and compares routed execution with the direct emitter. A FIX FUNCTION result crosses at the other representation entirely; see its own entry below.
- FASTCALL/WATCALL procedure definitions — the routed prologue spills the same physical inputs as the direct one before allocating its own slots. FASTCALL remains word-only (MSFASTCALL/BCFASTCALL, added later, carry the vendors' typed rules). WATCALL uses one shared allocator on both sides: words take AX/DX/BX/CX, LONGs take DX:AX or CX:BX, and failure to find a legal pair moves that and every later argument to the right-to-left stack overflow. Pair spills run high-to-low so the low word begins each contiguous little-endian frame cell. Watcom's caller, not its callee, removes overflow. `CallingConventionTests` executes the mixed word/LONG/pair-exhaustion case through both emitters and asserts the routed body was actually selected; `CInteropTests` pins the same mixed signature against a genuine Watcom object when the vintage toolchain is available.
- FIX FUNCTION results — a FIX result crosses at the opposite representation from a FIX argument, and the asymmetry is the direct emitter's rather than a choice. An argument travels as the raw scaled i64 cell; a result is converted by the callee's epilogue (`FILD qword` then `rt_fixdn`) and returned as the NUMERIC value in ST(0), which the caller then re-quantizes with `rt_fixup` where it stores it. The routed path previously returned the raw cell, a second and incompatible convention that would have made a routed callee and a direct caller disagree by ten to the `pbvFixDigits` power. It now declares the F80 result, converts in `ReturnFromFunction`, and scales straight back at the call site so the surrounding FIX-typed expressions still see the cell — the same down/up pair the direct emitter emits, neither half foldable because the exponent is a runtime cell. `BackendFixBcdTests.Route_GivenFixFunctionResult_ThenTheNumericValueCrossesInSt0` moves `pbvFixDigits` to four before the calls and uses an argument not representable at two places, in both optimizer modes.
- Array parameters — an array crosses as one near pointer to a DESCRIPTOR, never as element storage, and the descriptor's layout is the direct emitter's (`+0` segment, `+2` data offset, `+4` element size, `+6` rank, then a word lower bound and extent per dimension). That choice is what makes a mixed image work: the block belongs to the caller, so its shape is settled by the ABI rather than by whichever emitter compiled the callee. A routed caller fills a fresh block at the call site — which is also what the direct emitter does for a static array's shadow descriptor — and a routed callee widens the fields into an ordinary frame descriptor on entry, after which element addressing and `LBOUND`/`UBOUND` work unchanged. The block address stays two separate words rather than becoming a pointer, because the routed backend's far pointers all live in the single `rt_arrseg` heap segment while a static array's storage is in `DS`; a composed far pointer is an address former with no register to hold it, so the pair is combined at each use. `BackendArrayParameterRoutingTests` executes static, dynamic, two-arrays-through-one-parameter, forwarding a parameter onward, and a string-element read against the direct build in both optimizer modes. The paged and `ABSOLUTE` classes decline as arguments: their element addresses are not one segment plus one offset, so there is no data pointer the block could carry.
- `CHAIN` in the module body — the IR already lowered both halves of the handoff (`LowerChain` streams the COMMON block out, `LowerChainCommonLoad` absorbs it at the head of the body), and the filter that refused it only ever matched a **top-level** `ChainStmt`. A `CHAIN` inside an `IF` was therefore already routing and already passing `BackendChainTests`, handoff bytes included, so the filter was removing the one shape that differed by nesting alone. `Run_GivenATopLevelChain_ThenTheModuleBodyStillRoutesAndAgreesWithTheDirectEmitter` runs both passes and compares the routed handoff file with the direct one byte for byte.
- 8086 register pressure in a routed body — this was a blocker in its own right, and the only one that was not a construct: a body combining two descriptor bound reads with a read-modify-write of an element declined with `allocation: no register assignment, and nothing left that can move to memory`. The cause was not the arithmetic width and not the x87. A GEP at a constant displacement was selected as an `LEA` into a register of its own, so each of a descriptor's six fields took a BASE register — and a value used as a memory base is the single thing the spiller cannot relocate, which is why the failure is a hard decline rather than a slowdown. It was isolated by comparing against the IDENTICAL body over a shared dynamic array, whose fields are absolute data cells needing no base: 6 distinct bases and 117 instructions against 3 and 68. Folding the displacement into the access brings the parameter form to exactly the shared form's 3 and 68, and every previously-declining body routes and executes identically to the direct build in both optimizer modes. `BackendGepAddressingTests` pins both the base count and the allocation, over a record's members as well as an array descriptor's fields, so the fold is not special-cased to arrays.
- `REDIM` through an array parameter — and the DIRECT emitter turned out to be the wrong one. `SlotOf` mints a private data cell for an array parameter, so a callee's `REDIM` recorded the new block where nothing reads it: genuine PBC 3.50 answers `UBOUND` 9 and a cleared array after a callee redimensions to `1 TO 9`, while this compiler answered the OLD bound with the old contents intact, and element writes landed in the new block regardless. It printed plausible numbers rather than faulting, which is why it survived. Both emitters now reach the caller's own descriptor — the direct one through `DescriptorAccessorOf` (which clobbers `SI`, so the `PRESERVE` copy's descriptor read has to precede its `SI` load), the routed one by writing the caller's block back and re-reading it after the call. `tests/diff/DIFF124.BAS` compares against the real compiler.
- Split array ownership across the two paths — passing an array to a procedure is invisible to a name-based analysis, because the callee refers to its own parameter. Two guards were blind in the same way: the escape set left such an array in the caller's frame while the callee rewrote the direct emitter's packed block, and `CanCallDirectCallee` had only ever refused array parameters incidentally, as part of a shape check that stopped applying once they began routing. An array handed to a procedure now escapes, and a routed caller will not hand one to a callee the back end did not take.
- Assignment into a string array parameter — the guard that refused it exists because a RECORD element is copied by address, and a `memcpy` would take the far pointer for a near one. A string element is not in that position: its cell holds a HANDLE, one word, and both consumers of the address move exactly that word — the read loads it and the assignment stores the new one over it. Neither hands the ADDRESS to a string routine, which is what could not survive losing a segment. Proven by `BackendArrayParameterRoutingTests`, which writes through the parameter to an element the caller can still see, in both optimizer modes.
- BCD parameters and results — a BCD cell IS ten bytes of x87 extended, which is the value channel EXT already crosses on, so admitting it removed a restriction rather than adding a representation. Both directions execute against the direct build in both optimizer modes.
- `REDIM PRESERVE` through an array parameter — the semantics were always right on both paths; what kept it out of the corpus was 8086 register pressure in the routed body, and the constant-offset GEP fold removed that. It is back in `tests/diff/DIFF124.BAS`, so the oracle covers both halves of the reallocation.
- Procedure-local error handling — `ON ERROR` / `RESUME` / `TRY` already lower to inline handler intrinsics. `ProcedureErrorHandlerPreservation` adds the procedure-boundary ABI rule the module body does not need: save the caller's `rt_onerr`/`rt_onerr_bp`/`rt_onerr_sp` triple in this invocation's frame and restore it before every `RET`. `BackendProcedureErrorHandlerRoutingTests` executes both normal return and an inner handled fault while proving the outer caller trap is restored, with optimization on and off.

### 2. One owner for program state

The temporary mixed routed/direct architecture has duplicate representations for some state (for example DATA cursors and shared dynamic-array descriptors). Full ownership must make those single-source again. Split-routing guards may be deleted only after there is no direct side left that can observe the competing representation.

String ownership, error-handler state, DATA/RESTORE state, dynamic-array descriptors, COMMON/CHAIN state and file/runtime state all need explicit IR/runtime contracts rather than implicit direct-emitter lifetime.

**Checked, and the ordering is structural rather than a matter of effort.** The tempting move is to unify each representation NOW so the guards can go before deletion. For DATA that is not available in either direction:

- the routed side cannot adopt the direct emitter's absolute `rt_dataptr` and `rt_readdata`, because the portable runtime has no such routine — `runtime/pbc_rt.h` defines none, and the IR's blob-plus-index form is exactly what lets the C and LLVM back ends read DATA at all;
- the direct side cannot adopt the index, because its emitted bytes are what the golden gate holds byte-identical to the genuine compilers.

So each representation is correct for its own path, and neither can move while both paths exist. That is why the gate says the guards may be deleted only after there is no direct side left to observe the competing representation — the guards are a consequence of gate 5, not a prerequisite for it. The four are `DataReadersRouteTogether`, `SharedDynArrayUsersRouteTogether`, `RewrittenSignaturesRouteTogether` and `CanCallDirectCallee`.

The corollary is that the critical path runs through **gate 4**, not gate 2: the 61 emitted-code fixtures that fail with routing default-on are assertions about the direct emitter's instruction sequences, and they can only be re-pointed at the routed path once the routed path delivers the optimizations they name. That is the 12/55 list above.

### 3. Behavioral equivalence

**Routing can now be made mandatory, and that is the only way these gates ask a real question.** `RequireBackend` (`PBC_X_BACKEND_STRICT` / `--x-backend-strict`) turns a decline into a compile error instead of a fall back. With a fallback present every gate below is satisfied by construction: a decline is invisible, the program still compiles, and the differential still agrees — because for that body *both sides ran the same emitter*. A bodiless EXTERNAL declaration is exempt; it is a link import with no code to emit on either path.

Where that leaves the two gates today:

- the pb36 corpus compiles **completely** with routing mandatory, in both optimizer modes — `MandatoryRoutingTests` pins it, and pins that the mode really does reject the constructs that decline, so it cannot pass vacuously;
- the genuine-compiler battery run with routing mandatory scores **548 pass / 0 fail / 0 skip** — the same as with the fallback. Every program in the battery, in every dialect, in both the direct and the round-trip lane, compiles with the direct emitter forbidden from taking any body. Those 11 are the whole remaining distance for this gate, and they are all historic dialects, which is why the pb36 corpus does not see them:

**This gate is now met for the battery.** It was 526/11 when the measurement first existed. What closed, in the order it was found:

- **BASCOM half-away-from-zero rounding** (6 programs) — not a missing ABI row; no such routine existed. `rt_rndaway` is `rt_round`'s body without the decimal-places scaling, in a runtime section of its own, because the trimmer emits per section and sharing `rounding` would have added its bytes to every program that rounds at all.
- **A whole integer constant on the float path** (2 programs) — a constant the front end typed as a float and the folder left whole (`32767 + 1` promoted past INTEGER). It goes in the same qword pool as any float literal, guarded on round-tripping so a value the pool cannot hold still declines rather than being quietly rounded.
- **BASICA/GW source control cannot reach** (2 programs) — `DEADTEXT`'s line 40 is arbitrary text a `GOTO` skips, and the language never parses a line execution does not reach. The direct emitter's own reachability set is handed in rather than recomputed: two analyses would be two answers to a question that must have one. A deferred line that IS reachable still declines.
- **Microsoft Binary Format** (1 program) — BASICA/GW floats are stored in MBF, which the x87 cannot compute on, so every load converts to an x87 compute value and every store converts back. `rt_mbfld`/`rt_mbfst` handle MBF32; `rt_mbfld8`/`rt_mbfst8` handle MBF64 without narrowing its 56 significant bits through IEEE64. The routines take the cell's near OFFSET, so an MBF number is converted where it lies and never becomes a register-resident value. What originally blocked MBF32 was a level up: `mem2reg` had promoted the cell, and a phi has no address for the conversions to work through — so an MBF cell is refused promotion. Scalar frame cells and near static-array elements now keep that address through an alloca or computed element pointer. Dynamic/far-array elements and procedure ABI crossings remain separate address/ABI work and decline rather than lose their format.

**Every figure here was taken with the strict flag verified live** — against a construct that must decline, and against the same construct compiling cleanly without it. An earlier measurement reported a clean strict sweep that was really the ordinary gate with the flags silently ignored, because the branch predated the flag.

### 4. Optimizer replacement

**Measured.** `OptimizationBatteryTests.Battery_GivenScenarios_WhenTheBackEndIsForced_ThenTheUnmetListDoesNotGrow` runs the battery's expectations with routing forced: **3 of 55 are unmet** (CODEGEN 3, RANGES 0), recorded as a baseline so the list can only shrink. It was 11; section 4c is what the other eight turned out to be.

Reported rather than gating, because almost every assertion names a specific INSTRUCTION and a routed sequence reaching the same result by another shape is not a regression. Telling a missing optimization from a fixture that merely encodes the legacy instruction sequence is done one at a time, by argument.

**An unmet expectation can mean the routed path is BETTER, and the first one examined was exactly that.** `IndexRangeUnknownKeepsCheck` is the control proving the range lattice does not simply drop every bounds check, and under routing it emitted no `rt_raise` call at all. It was not a missing check: measured by call count in the procedure's extent,

| call shape | direct | routed |
|---|---|---|
| `Keep 4` — one constant site | 2 | **0** |
| `Keep 4` and `Keep 7` | 2 | 1 |
| index from `VAL(COMMAND$)` | 2 | 2 |

the routed back end's interprocedural propagation **proves** the index in range from a single constant call site and drops the check correctly — more than the direct emitter manages. A control whose premise an optimizer can discharge is not a control, so the scenario now has two call sites with different values and the range is genuinely unknown. That is one fixture rewritten rather than one pass written, which is the distinction the note below is about.

The forced-backend optimizer fixture is a separate gate from semantic coverage. Its remaining failures are a work list for IR or machine passes, not reasons to preserve syntax-to-machine lowering. Move a transformation according to what it knows:

- language/semantic facts -> IR analysis/pass;
- target-independent algebra/data-flow -> IR pass;
- x86 instruction shape, addressing, stack/register cost -> machine-IR pass;
- ABI prologue/epilogue and runtime calling rules -> x86 backend.

Do not reproduce direct-emitter implementation structure merely to satisfy a byte-pattern fixture. Rewrite fixtures that only encode the legacy instruction sequence when the routed sequence is measurably equivalent or better.

### 4a. What default-on routing costs today

Measured by flipping the default and running the suite **with `DOSBOX_EXE` set**: **63 failures of 6488**, against the 109 this document used to record. The split is what matters:

- **61 are emitted-code assertions** — `Emit_*`, `InlinePolicy_*`, SIMD `Compile_*`. The same class gate 4 describes: fixtures naming an instruction the routed path reaches by another shape.
- **2 are execution failures**, one of which is the pre-existing TIMER corpus case.
- **0 are tail recursion.** This document recorded the deep-recursion pair as the ones that settle it — *"not code quality; it is a behavioural promise"* — and they now run and pass.

The one genuine behavioural regression the measurement found has been fixed, and it was **not** a retirement-only defect: a routed BYTE/SBYTE FUNCTION returned its result in AL alone, leaving AH as whatever ran last, while the direct emitter loads a byte result zero- or sign-extended into AX. A directly-emitted caller therefore read garbage in the high byte. `FileUtil_CanRead` answered -255 where it meant 1; the comparison against 1 simply failed and the program carried on. It is invisible while both sides route, which is why it survived. `BackendByteResultTests` pins it, with a callee that dirties AH on purpose and an assertion that the mixed boundary is real.

**Run it with the emulator.** The first measurement skipped 279 tests without `DOSBOX_EXE`, including both tail-recursion cases and the whole corpus run — and would have reported a smaller number that had never executed the program which found the bug.

#### Re-measured: 62 of 6493, and none of them behavioural

| | count |
|---|---|
| emitted-code assertions | 57 |
| the interpreter missing an opcode | 3 |
| pre-existing TIMER corpus case | 2 |
| behavioural failures caused by routing | **1, found later — see below** |

**That table was wrong, and the way it was wrong is the lesson.** A fixture failing under routing was
classified as an "emitted-code assertion" and pinned to the direct emitter, and one family of them was
not that at all. `$CPU 8086` with `! PADDW MM0, MM1` compiles two different programs:

| | image | contains `0F FD` |
|---|---|---|
| direct emitter | 2003 bytes | no — it EMULATES the instruction on plain 8086 |
| routed | 1217 bytes | **yes — the machine the source named cannot execute it** |

The `CodeGen/InlineAsmVirtualization*` family lowers the packed-integer and 32-bit surfaces onto
instructions the declared target actually has. The routed path has no such lowering: `IrInlineAsm`
carries the text and the machine emitter assembles it verbatim. Measured across tiers, the two agree
only where the instruction is natively supported — `$CPU MMX` agrees, `8086`, `80386` and `SSE2` all
diverge, the last because SSE2 does not bring the MMX register file with it.

An image that faults on its own target is a behaviour, not a shape. **Pinning the fixture is what hid
it**, which is precisely the failure this document warns about elsewhere: a check that still runs,
still passes, and measures nothing. The routing now declines a body carrying inline asm above the
declared CPU, so the direct emitter picks it up and the production build is byte-identical to it;
`BackendInlineAsmVirtualizationTests` pins that on the PRODUCTION configuration, with no
`UseExperimentalBackend` in it, so it cannot be hidden the same way twice.

**That looked like the reason `CodeGen/` could not be deleted, and it turned out to be the reason it
nearly could.** ISA emulation was the one thing the direct emitter did that the routed path could
not — but the emulator does not depend on the direct emitter at all. It operates on inline-asm TEXT
and an `Assembler`, which both paths have. It was only ever *reached* through the direct emitter.

`MachineEmitter.EmitFunction` now takes the target's ISA policy as a callback, exactly as it takes
callee labels and data cells, and for the same reason: what a target can execute is knowledge the
code generator holds, and the machine emitter should not grow a second copy of it. The routed path
reaches the same emulator, so `$CPU 8086` with `! PADDW MM0, MM1` emits no `0F FD` on either path and
the body still routes — the alternative, declining it, would have been correct and would have cost
the routing every program with a line of portable SIMD in it.

`InlineAsmZeroOverheadTests` and `RuntimeTargetPolicyTests` came off the pin with that change: 27
assertions back to covering production, and the `$OPTIMIZE SPEED` erasure of a provable no-op
identity works routed too, because it lives behind the same policy entry.

So the emulator is shared infrastructure, not direct-emitter code, and it survives the deletion on
its own merits. What is left pinned is 30 assertions in five fixtures, and those are genuine missing
optimizations rather than missing features: auto-vectorization, the O0308 array preflight, search
selection, dead-global cascades and float result forwarding. A program compiled without them is
correct, just larger.

The three that looked behavioural were not. `Rotate32_*` asserts CF/OF against the 386 definition and died with *"unimplemented opcode 66 D1"* — the direct emitter reaches for the imm8 form of the dword shift group even when the count is one, the routed emitter uses the shorter `D1` encoding, and `Cpu8086` only decoded the former. Same instruction; `Shift32` already carried the flag definition for all eight operations. That is the strict oracle needing an opcode, not the routed path needing a fix.

**The 57 are not uniformly re-pointable, and two worked examples say why.** Each has to be read before it is rewritten, because a fixture failing under routing can be failing for a reason that has nothing to do with routing:

- `DialectMetaClaims` drove three claims — `cpu.tier`, `optimize.speed`, `error.overflow` — from a body assigning both operands as literals. A strong enough optimizer computes the result at compile time, and then there is no arithmetic for `$ERROR OVERFLOW` to wrap, no multiply for a CPU tier to widen and nothing for `$OPTIMIZE` to choose between. Reading the operands instead takes pb36 from **3/7 to 5/7 on the ordinary build**: those claims were never failing, they were unmeasured, and the direct emitter only scored better because its propagation is weaker.
- `FloatResultForwardingTests` looks for `FLD [BP+disp8]` immediately before `MOV SP,BP`, across the WHOLE image — so it answers "does any procedure here reload a float before tearing down", which is true of the caller whatever the function under test does. Scoped to the function, routed and direct emit **byte-identical** code, and both contain the marker: O0102 keeps an `FSTP`/`FLD` pair for a float on purpose, to a scratch cell, because that round trip is what rounds the 80-bit x87 value down to SINGLE. The detector cannot tell the eliminated frame-slot reload from the deliberately-kept narrowing one. There is no routing difference here to re-point — the fixture needs the result slot's offset to say what it means, which is a fixture-design change rather than a retirement one.

So the 57 are a real work list, but the unit of work is "read the fixture, find what it actually measures", not "swap an instruction name". Two of the first three examined turned out to be measuring nothing on either path.

### 4b. What the gate-4 work actually turns up

Working the first item on the list produced a chain worth recording, because each step found the next and none of them was the missing optimization the list appeared to name.

1. `IndexRangeUnknownKeepsCheck` is a CONTROL. Under routing it emitted no `rt_raise` call, and the reason was that the routed interprocedural propagation **proves** the index in range from the scenario's single constant call site and drops the check — correctly, and more than the direct emitter manages. A control whose premise an optimizer can discharge is not a control, so it now has two call sites with different values.
2. That made the two paths DISAGREE on the second call: direct answered `unknown 7`, routed `unknown 0`. Genuine PBC 3.50 answers **0** — a local `DIM` array is re-zeroed on every entry.
3. So the direct emitter was wrong: `StackLocalsOf` excludes arrays, so a local array gets a data-segment slot that the frame's `REP STOSW` never reaches, and it kept whatever the previous call left. It is now cleared on entry, excluding `STATIC` (persisting is its meaning), parameters (the storage is the caller's), `STACK` arrays (already in the cleared frame) and dynamic ones (no storage until `DIM`/`REDIM`, which zeroes what it returns).
4. Fixing that invalidated the battery golden — the value recorded there **was** the bug — and broke `Emit_GivenIncrWithAmount_WhenPb36_ThenMemoryAddImmediate`, which scans the WHOLE IMAGE for a byte pattern: the extra prologue in its array variant lifted that variant's count to equal the other's without either `INCR` changing. It now scans the procedure's own extent, which is what its claim is about.

The lesson for the rest of the list: an unmet expectation is a question, not a defect report. Two of the four steps above were the routed path being right.

### 4c. Working the rest of the list: 11 unmet down to 3

Asking that question of the remaining ten produced three answers, and only one of them was a missing optimization.

**Five were the scenario folding away.** Each is a `NOINLINE` SUB driven from the main body by a single literal argument, and the routed path's interprocedural propagation substitutes it and evaluates the whole body at compile time — so the construct the scenario exists to measure is no longer in the image to assert about:

| scenario | direct | routed | what survives routing |
|---|---|---|---|
| `DivideByConstantIsReciprocal` | 55 B | 19 B | `MOV AX,0019` — the division done at compile time |
| `ConstantStoredAsImmediate` | 53 B | 25 B | `MOV AX,8001` — the whole conditional resolved |
| `IntegerMaxFoldsWithoutFpu` | 123 B | 56 B | `MOV AX,0008` |
| `IntegerSignIsBranchless` | 181 B | 72 B | `MOV AX,1` / `MOV AX,FFFF` / `XOR AX,AX` |
| `MinMaxDiamondFolds` | 281 B | 109 B | `MOV AX,0008` |

This is `IndexRangeUnknownKeepsCheck` again, and the fix is the same: a second call site with a different value, so the argument is genuinely unknown on both paths. Each second site was also chosen to take the *other* arm of its scenario's branches, so it earns its place on the direct path too. Varying one argument is not always enough — `IntegerMaxFoldsWithoutFpu` needed both, because leaving `b%` a literal turns the compare into `CMP AX,imm`.

**Three were the same operation in a different operand form.** Not a different result, not a worse one — the assertion simply named one encoding:

| scenario | direct | routed |
|---|---|---|
| `DivideByConstantIsReciprocal` | `MOV BX,6667` / `IMUL BX` | `MOV CX,6667` / **`IMUL CX`** |
| `IntegerMaxFoldsWithoutFpu`, `MinMaxDiamondFolds` | stage into BX, `CMP AX,BX` | **`CMP AX,[BP+4]`** |
| `LongCompareNarrowedToWord` | stage both sides, `CMP AX,BX` | **`CMP WORD PTR [BP-6],50`** |
| `HotAccumulatorWinsTheRegister` | `ADD DI,[BP-4]` — scratch from memory | **`ADD SI,AX`** — neither operand in the frame |

A `present` assertion may now name alternatives as `a|b`, holding when any occurs, so a fixture states which encodings of an operation it accepts rather than which one emitter happened to pick. The last row is the sharpest: that scenario is *titled* `HotAccumulatorWinsTheRegister`, and the routed path keeps both operands in registers with no frame at all (30 bytes against 85) — naming only `add-di-mem-bp` would have failed the emitter that does the thing better.

**One was not a code difference at all.** `LongCompareNarrowedToWord` measured 16 bytes under routing — a prologue cut mid-`REP STOSW`. `ListingInfo.RuntimeLabels` reports every bound `rt_*` label as an offset, but a few are bound `IsConstant` and are *values*: `rt_bss_words` is a word count. On the routed layout that count (1156) happened to fall inside the procedure, and four separate fixtures were using those offsets as code boundaries. `ListingSymbol` now carries `IsConstant`, the fixtures skip them, and `--list` prints a constant as `=XXXX` so it cannot be misread as a place. The procedure is 221 bytes and had narrowed correctly all along.

**The three that remain are one missing pass.** `AccumulateOverArrayIsHandQuality` (2) and `MaxScanReadsEachElementOnce` (1) both walk an array by index, and the routed path recomputes the address every iteration where the direct emitter steps a pointer:

```
routed:  89CA 01D2 19D2   sign-extend CX into DX — a 16-bit index, widened to 32
         89CE D1E6 D1D2   SI = CX*2
         8D38             LEA DI,[BX+SI]
         8B15 01D0 41     MOV DX,[DI] / ADD AX,DX / INC CX
direct:  033F 83C302      ADD DI,[BX] / ADD BX,2
```

That is induction-variable strength reduction, and the 32-bit widening in it is the same habit that drives the register pressure recorded above. It is the last thing between the routed path and this battery.

### 4d. Why the last three are not a small change

`InductionVariableSimplification` already exists and already runs. It does not fire here for a reason it states itself: *"Values from other phis, casts, division/right shifts, calls and memory are rejected."* The index reaches the address through a cast —

```llvm
%i = phi i16 [ 0, %entry ], [ %5, %for.body1 ]
%1 = sext i16 %i to i32
%2 = shl i32 %1, 1
%3 = getelementptr i8, ptr %v, i32 %2
```

— so the affine matcher stops at `%1`. Accepting a **widening of the counter itself** is sound whenever the extension is exact over the loop's own trip count (`sext(i + step) = sext(i) + step` while the narrow add does not wrap; a zero-extension additionally needs the value non-negative), and `CountedLoop` already carries the exact `Trips` needed to decide it.

That was tried. It produces precisely the intended IR — the `sext` and `shl` disappear, an offset phi advances by 2 — and the loop body drops from 24 bytes to 21, losing two shifts and a sign-extension per iteration. **It is still not shippable, for two reasons found only by running the whole suite:**

1. **Four corpus main bodies stop routing** (`DIFF53`, `DIFF91`, `DIFF92`, `DIFF93`), against a `BackendCoverageTests` baseline of zero. A change made to advance retirement moved four programs the wrong way.
2. **It breaks the IR→BASIC round trip.** `IrBasicWriter.Undo` reverses a byte offset syntactically — `mul`, `shl`, or a constant — and a strength-reduced offset is an opaque phi, so it raises *"a subscript whose byte offset is not a multiple of 2"*. That writer is how `IrPassObservableEquivalenceTests` proves a pass observable-equivalent, so every IR pass has to keep the module writable back to BASIC. Reversing the recurrence means recognising the offset phi and re-deriving the index from the counter phi beside it — the exact inverse of the transform, and a bounded pattern, but it has to be written.

And the IR is still one layer short even then: the offset recurrence is **i32**, so the emitted loop carries `ADC DX,0` for a high word that cannot be nonzero over a 50-element array. The root is `IrLowering.cs`, where every subscript is `Coerce(..., PbType.Long)` before the index arithmetic. Narrowing it is its own piece of work — the bounds check needs the wide value so an out-of-range LONG subscript traps rather than wraps, so only the arithmetic *after* a passing check can be narrowed, and only where a check ran.

So the remaining three are: one pass change that is written and understood, plus a writer inverse, plus an index-width narrowing — in that order, each measured against the corpus census rather than against the battery alone.

### 5. Production routing becomes mandatory

**The default is flipped: `UseExperimentalBackend` is ON.** Every program `pbc` compiles now goes
through the IR path. `PBC_X_BACKEND=0` / `--no-x-backend` still selects the direct emitter, which is
retained only for the fixtures below.

What that cost, measured rather than expected:

| | |
|---|---|
| golden gate, routing default-on | **552 pass / 0 fail / 0 skip** |
| behavioural failures caused by routing | **0** |
| fixtures asserting the direct emitter's byte shapes | 57, now explicitly pinned |

The golden gate is the one that matters: with the optimizer off, output is byte-identical to all 19
genuine vintage compilers for every historic dialect, with the IR path doing the compiling.

**About the pinning, because it is the part that can be done dishonestly.** The 57 fixtures were
written when the direct emitter was the only one, and every one of them asserts an INSTRUCTION -
`CMP AX,BX`, `IMUL BX`, `ADD DI,[BP-4]`. Routing reaches the same results by other shapes, so under
the new default they were measuring which emitter ran rather than whether the optimization happened.
They are not disabled and not relaxed: each now says `UseExperimentalBackend = false`, which is what
it always meant. `OptimizerTests` already carried a `CompileWithBackend` sibling for exactly this
distinction, so the file's own design had anticipated it.

That leaves the work list, and it is the honest cost of the flip: **those 57 assertions no longer
cover production.** The compensating coverage is `tests/optimize`, which measures the same
optimizations on the routed path and stands at 3 of 55 unmet. Moving a fixture from `Compile` to
`CompileWithBackend` is the unit of work, done by reading what the test means - and two of the first
three read turned out to be measuring nothing on either path.

Remaining, in order:

- move the 57 pinned fixtures onto the routed path one at a time, or delete the ones that only
  encode the legacy sequence;
- close the last three battery expectations (section 4d);
- then make declines errors rather than fallbacks, and delete legacy statement/expression/procedure
  emission, keeping the DOS image/runtime/linking services the x86-16 backend still uses;
- finally remove `UseExperimentalBackend`, `PBC_X_BACKEND`, `--x-backend`/`--no-x-backend` and the
  split-ownership routing logic that only exists for mixed images.

**Gate 1 is closed: the routing declines nothing.** The last row was `ERASE` of an ABSOLUTE array,
and it was a representation problem rather than a semantic one - the routed lowering held the
segment as a compile-time constant, so unmapping the view had nowhere to land. It now holds the
segment in a cell, as the direct emitter always did; the cell costs nothing where no `ERASE`
intervenes, because mem2reg promotes an alloca stored once with a literal and SCCP folds the load
back to the immediate. `BackendRoutingGateTests`' decline list, the test consuming it, and
`MandatoryRoutingTests`' two premise tests are deleted rather than kept empty - all three asked for
exactly that in their own comments, because a routing that refuses nothing cannot be shown to be
refusing. The census is the live measurement: **330/330 functions routed in both optimizer modes,
177/177 module bodies owned**, only bodiless `EXTERNAL`s declining.

The oracle corrected a language form on the way: genuine PBC 3.50 **refuses**
`DIM v%(0 TO 3) AT &HB800` with *"Error 489: Array is already static"* - an array carrying an `AT`
segment has to be `DYNAMIC`, and we accepted the static spelling. `DIFF125` and `DIFF126` pin the
pair. Neither exercises an access AFTER the `ERASE`: genuine terminates the program there rather
than answering, so there is nothing to diff, and no emitter reproduces it.

### What deleting `CodeGen/` actually costs, measured by deleting it

The deletion was carried out, the whole solution built clean, and `pbc` produced a working hello
world. Then the suite ran: **1193 failures of 6496.** The removal is reverted, and what it measured
is the point.

Two symptoms, one cause. `Label p_Demo was referenced but never bound` - a procedure that does not
route is now never emitted, so its call site dangles - and, downstream of that, programs executing
into their own data (`unimplemented opcode 3F`). With the fallback gone, a decline is not a quiet
handover; it is a program with a hole in it.

The decline reasons are the work list, and this is the first time they have been enumerated over
**everything the tests compile** rather than over `tests/diff`:

| reason | count |
|---|---|
| `lowering: the module did not lower to IR` | 3596 |
| `selection: inline asm: a name in it is not a variable this pass could bind` | 200 |
| `lowering: unsupported type for IR lowering: ProcPtrType` | 20 |
| `selection: cast: ZExt u8 -> i32` / `-> i16` | 10 |
| `lowering: unsupported statement: OUT` | 4 |
| `selection: operand: IrCast has no register` | 3 |

**The census was not wrong; it was narrower than it read.** `BackendCoverageTests` reports
"330/330 functions routed, 177/177 module bodies owned" and every one of those numbers is true - of
`tests/diff`. Read as a statement about the language it is not, and acting on it as though it were
is what put a deletion in front of 1193 failures. A survey that covers a subset and reports a total
is the same defect as a fixture that scans a whole image for a marker every epilogue carries: the
number is real, and it answers a different question than the one being asked.

The 3596 turned out to be a REPORTING defect rather than 3596 problems. `RouteMain` answered every
module-level decline with the literal string *"lowering: the module did not lower to IR"* while the
actual reason sat in a local one call away - `TryLowerModule` records the construct it refused on.
That is fixed, and with it the list stops being one enormous unknown.

Measured again afterwards, in two scopes:

- **`tests/**` : 346 of 348 programs route completely**, the two exceptions being a callee with no
  link symbol. The routing is in better shape here than the raw decline count suggested.
- **The SVGA corpus** - the real-world body `CorpusCompileTests` builds - is where the work is, and
  it is a ranked list rather than a wall:

| count | gap |
|---|---|
| **448** | `selection: cast: ZExt u8 -> i16` (339), `-> i32` (94), `-> u16` (15) |
| 46 | `lowering: unsupported statement: OUT` |
| 37 | `selection: 32-bit binary: Shl` with a non-constant count |
| 20 | `allocation: a value used as a memory base or index is live across a full-register op` |
| 34 | `lowering: intrinsic STRPTR` (19), `CODEPTR` (12), `CODEPTR32` (3) |
| ~16 | `routing: global '.dyn.g.<name>' has no cell the emitter can address` |
| ~16 | `selection: call: rt_str_* takes a 32-bit value in a word register` |
| 14 | `lowering: unsupported member access` |
| 12 | `allocation: inline asm: AX/DI set by one ! statement and read by a later one` |
| 11 | `lowering: unsupported statement: CallPtrStmt` |
| 11 | `lowering: unsupported lvalue` |

**Byte zero-extension is nearly half of everything.** `SelectCast` handles `ZExt` from bool to word,
from word to dword and from either to qword, and has no case for a BYTE source - so `u8 -> i16`
declines 339 times over one corpus. On an 8086 it is `XOR dest,dest` plus a move into the low half,
or `MOVZX` from a 386; the same extension already exists in `SelectRet`, written for the BYTE result
ABI. One selector case is the largest single step left toward deletion.

**What the attempt did establish**, and what makes the eventual deletion mechanical rather than
exploratory:

- The routed path needs **four symbols** from the direct emitter - `TryDirectCell`,
  `ContainsErrorHandling`, `EmitStoreReadValue`, `EmitFarThunks` - plus `EmitDataArea`, which is the
  image's own layout (runtime constants, the DATA pool, literal and constant pools, variable slots)
  and belongs to neither emitter.
- Twelve pure-emission files delete outright. `CodeGenerator.cs` goes from 4458 lines to ~1200; what
  remains is the driver - `EmitExecutable`, `EmitUnit`, `DescribeImage`, frame layout, linking.
- `EmitFarThunks` does **not** go with it, and the bullet above already says so - the two
  contradicted each other and the deletion bullet was the wrong one. A routed DELEGATE names its
  adapter `thk_<proc>`, and `CalleeLabel` mints it by calling `ThunkOf`, which is what populates
  `_farThunks`; so the routed path both registers and needs the thunks. This was true from the moment
  closures began lowering, and a deletion that followed the old bullet would have taken every routed
  delegate's entry point with it.
- The O6 "inlined at every call site, so purge it" pass goes too, but it is a CONSEQUENCE of the
  deletion rather than a step available before it. Its predicate reads `!IsBackendRouted(p)`, which
  selects nothing only while everything routes - and `UseExperimentalBackend = false`, which 65 test
  fixtures still set, makes it select everything again. It is dead when the direct path is gone, not
  when routing is universal.

**Re-verify each item before acting on it.** Both of the two bullets above were written when they were
true and were false by the time they were read; the four shared symbols were re-checked at the same
time and all four still hold (`TryDirectCell` at `CodeGenerator.Backend.cs`, `ContainsErrorHandling`
beside it, `EmitStoreReadValue` reached from the shared `EmitDataArea`, `EmitFarThunks` as above). A
plan for deleting code ages against the code it describes, and this one aged in the direction that
breaks things quietly.
- ISA emulation for inline assembly does NOT go, and must not: it is reached through a callback now
  and is shared infrastructure rather than direct-emitter code.
### What is left, measured rather than estimated

With gate 1 met, nothing that COMPILES needs the direct emitter any more. What still holds
`CodeGen/` in the tree is the tests, and the shape of that debt is not what "57 fixtures that assert
its byte shapes" suggests:

| | files | what deleting the emitter does to them |
|---|---:|---|
| use `UseExperimentalBackend = false` at all | 65 | |
| ...and also `= true` | **55** | lose their ORACLE - they compare routed against direct |
| ...direct only | **10** | lose their SUBJECT - they assert the direct emitter's byte shapes |

The 10 are `ArrayParameterRedimTests`, `AutoVectorizeTests`, `OptDeadGlobalsTests`,
`FloatResultForwardingTests`, `SearchAlgorithmSelectionTests`, `StackArrayTests`,
`O0308ArrayPreflightTests`, `BoundsCheckLoweringTests`, `SharedDivideTests` and
`InterpreterSanityTests`.

**The 55 are the interesting half, and they are less alarming than the count.** For every historic
dialect the oracle is not the direct emitter at all - it is the genuine vintage compiler, and the
golden battery already asks it 568 times per run. The direct emitter is the only second opinion for
**pb36-only** constructs, where no vintage compiler exists to ask: wide integers, closures,
delegates, `USING` blocks. Those tests need absolute expectations rather than a comparison, which is
what a differential test should carry anyway - two emitters can agree on nonsense, and during this
work agreement is precisely what revealed three WRONG EXPECTATIONS of the author's rather than three
compiler bugs.

And `CodeGen/` is 65 files and ~31k lines of which the routed path needs a substantial share: the
whole-program driver, the Tier-1 optimizer pre-passes, `RuntimeTrimmer`, and the routing bridge in
`CodeGenerator.Backend.cs` that the routed path enters at 23 call sites. Deleting the emitter is a
SEPARATION across that directory, not a removal of it - which is what the top of this document says,
and is why the work is sequenced as gate 5 rather than as a cleanup.

## Reference architecture

This split follows the same layering used by LLVM's code-generation pipeline: target-independent IR optimization is followed by target machine lowering, scheduling, target-specific machine optimizations and register allocation. x87 stack handling and ABI mechanics therefore belong in the x86 backend rather than in a target-neutral source emitter.

## Completion

The last step deleted what was left of the syntax-level compiler. The direct emitter's statement and
expression emitters had already gone; this step removed every syntax-level optimizer pass with them:
`OptCommonSubexpr`, `OptCopyProp`, `OptDeadGlobals`, `OptFloatDemotion`, `OptInlining`, `OptIpcp`,
`OptLoopFusion`, `OptReachability`, `OptRegParm`, `IntervalRange`, `ValueFactReduction`, `KnownBits`
and the whole `CodeGen/Ssa/` directory. It also removed `CodeGenerator.UseExperimentalBackend` and
`RequireBackend`, so there is no longer a second path to select.

Each deleted pass has an IR counterpart except one: CSE is `Gvn`, LICM is `Licm`, IPCP is
`IpConstantProp`, inlining is `Inliner`, dead procedures are `GlobalDce`, float demotion is
`FloatDemotion`, dead stores are `DeadStoreElim`, SCCP is `Sccp`, value ranges and known bits are
`Ir/Analysis/IrRangeAnalysis` and `IrKnownBitsAnalysis`, and O0282/O0021 register parameters are
`Ir/Passes/PrivateCallingConvention`. Loop fusion has no IR counterpart yet (`docs/ROADMAP.md`).

Two syntax-level passes remain, `CodeGen/OptPruner` and `CodeGen/OptPureFold`, used only by the
`--emit-basic` decompiler in `pbc/Driver.cs`. The complete syntax walker formerly
`OptReachability.DescendantNodes` is now `Syntax/Ast/AstWalker.DescendantNodes`, used by the IR
lowering and the code generator.
