# O0367 — Exception-handler outlining

| | |
|---|---|
| **Status** | ✅ Implemented — intra-function exception-only placement for routed x86-16 machine code |
| **Stage** | Layout |
| **Source** | `Backend/ExceptionHandlerOutlining.cs`, `Backend/InstructionSelector.cs`, `Backend/MachineBranchCleanup.cs` |
| **Tests** | `Backend/ExceptionHandlerOutliningTests.cs`, `Backend/BackendErrorHandlerTests.cs`, `Backend/BackendProcedureErrorHandlerRoutingTests.cs`, `Backend/BackendErrorTrapTests.cs` |
| **Related** | [O0366](O0366-hot-cold-function-splitting.md), [O0275](O0275-cold-code-outlining.md), [O0105](O0105-hot-cold-splitting.md) |

## Specification

Place exception-only code after the normal instruction stream without a profile.
Unlike O0275 this is placement within the original function, not extraction into
a new frame. Runtime error dispatch restores the armed BP/SP and jumps to a
label; RESUME can jump back to a statement boundary in the same frame.

### Must

- Classify landing blocks named by `rt_onerr_arm` and regions reachable only
  from those landings as cold. Ignore synthetic never-taken verifier edges when
  finding normal reachability. Follow RESUME statement boundaries from the path
  that publishes them; treat other address-taken blocks as possible entries.
- Classify conditional nonreturning `rt_error` stubs, including bounds, overflow,
  numeric checks and exceptional re-raise. Do not infer coldness from user label
  spelling or unconditional ERROR statements.
- Keep the entry first; preserve labels, CFG, register assignments, implicit
  fallthrough chains, original frames and near-segment addressing. Stable-partition
  independently movable cold chains after the remaining chains.
- Run only on optimized routed x86-16 machine functions after allocation and
  before final branch shortening; decline inline assembly and unsupported layouts.
  Subsequent branch cleanup must not undo the separation.
- Keep normal TRY bodies and shared FINALLY / DEFER cleanup on the normal path.
  Static `$ASSERT` fails during binding and generates no runtime block.

### Should

Move machine-only blocks generated as part of a cold IR block together with it;
keep relative order within hot and cold groups. A region whose safety cannot be
established stays in place. The existing assembler handles fixups and relaxation.

### Could

Future fragment-level placement may pack cold tails from different procedures
onto a separate page. No page alignment or cross-segment transfer is required.

### Won't

Change runtime exception semantics, introduce helper calls, change ABI or move
opaque direct-emitter/foreign code. Shared cleanup is not assumed rare.

## Observable behavior

- Given a synthetic handler edge and an ordinary continuation, when optimized,
  then the handler-only code is placed after normal code, retaining its label.
- Given a conditional error stub, when optimized, then it is placed cold and
  its conditional branch still reaches it.
- Given shared cleanup or a handler also reachable by ordinary flow, when
  classified, then the shared code is not moved as exception-only code.
- Given an implicit fallthrough chain, when laying out cold code, then no
  fallthrough target changes. Repeating placement is a no-op.
- Given an actual error and RESUME (including RESUME NEXT), nested TRY or
  checked arithmetic, when compiled in either optimizer mode, then execution
  produces the same observable output as before.

## References

PB-specific semantics: [PB36](../PB36-LANGUAGE.md), IR lowering and the existing runtime.
General background: [LLVM exception handling](https://llvm.org/docs/ExceptionHandling.html)
and [basic-block sections with exception support](https://reviews.llvm.org/D73739).
The placement algorithm is original and uses PB machine IR; no external
implementation code is imported.
