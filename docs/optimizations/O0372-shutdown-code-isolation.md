# O0372 — Shutdown code isolation

| | |
|---|---|
| **Status** | ✅ Implemented — structural shutdown isolation for standalone native x86-16 DOS images; shared and opaque code stays ordinary |
| **Stage** | Layout |
| **Source** | `Backend/ShutdownCodeIsolation.cs`, `Backend/InstructionSelector.cs`, `Backend/MachineEmitter.cs`, `Backend/Targets/X86ProductionEmitter.cs`, `Runtime/DosRuntime.Core.cs`, `CodeGen/CodeGenerator.cs` |
| **Tests** | `ShutdownCodeIsolationTests`; `tests/diff/**/SHUTDOWN.BAS` in `scripts/run-diff-tests.sh` |
| **Related** | [O0370](O0370-startup-code-clustering.md), [O0367](O0367-exception-handler-outlining.md), [P0001](P0001-runtime-trimming.md) |

## The idea

Termination and cleanup — closing files, restoring the video mode, freeing the
heap, the `END`/`SYSTEM` path and the runtime's exit sequence — run **once, at
the end**. They belong on cold pages that never pollute normal execution.

For a trimmed image ([P0001](P0001-runtime-trimming.md)) this also groups the
runtime's own teardown with the program's, which is the natural pairing.

## Implementation

Structural phase evidence comes from process termination and the final machine
control-flow and direct-call graphs. Native user blocks and whole exclusive
helpers become deferred emission fragments. Runtime sections are already
independently placeable through [P0001](P0001-runtime-trimming.md); two closure
passes over actual assembler references separate ordinary dependencies from
shutdown-only sections without duplicating any shared code. Temporal phase
profiles ([O0370](O0370-startup-code-clustering.md)) can refine this proof in
future.

## Structural implementation contract

- **Must:** with optimization enabled, place reachable non-entry blocks that end
  in an explicit process termination (`rt_end` followed by unreachable) or a
  return from main after other reachable blocks of that function. Keep the
  relative order within both partitions, preserve SSA definition-before-use
  selection, and leave ordinary procedure returns alone.
- **Must:** in an optimized standalone trimmed DOS image, emit the existing
  exit procedure section after all other selected runtime procedure sections;
  preserve the dependency closure, label identities and termination semantics.
- **Must:** without optimization, or with opaque inline assembly, error-handler
  control flow or address-taken blocks, preserve the original user block order.
  Keep unselected runtime sections unselected.
- **Should:** preserve exact output and exit behavior for both optimizer modes,
  including an early END in a loop and a normal return from a subroutine.
- **Could:** use temporal profiles to prove larger shutdown-only regions.
- **Won't (this increment):** infer shutdown from an arbitrary CLOSE, FREE or
  SCREEN call, move opaque runtime sub-blocks or force page alignment/padding.
  Shared cleanup may run during steady state; the whole-image contract below
  uses conservative phase proof and complete existing section boundaries.

## Whole-image placement contract

- **Must:** after allocation and branch cleanup, defer reachable, non-entry
  process-terminal machine blocks (including main's implicit END) to one
  shutdown region at the end of standalone native DOS code. Restore explicit
  jumps wherever the original layout's fallthrough crosses the region boundary.
- **Must:** keep a predecessor with a known cleanup call in the same region
  only when every successor is already proved shutdown and it has no other
  calls; never infer shutdown from CLOSE, SCREEN or FREE alone.
- **Must:** in a closed direct-call module, place a helper wholly in shutdown
  when it is reachable through a shutdown call but not through any ordinary
  call or external/address-taken root. Traverse the actual final machine call
  graph, including tail transfers; retain recursive groups only when the
  whole group is shutdown-exclusive. Decline this refinement for unknown
  call edges, opaque functions or far entry thunks.
- **Must:** emit ordinary runtime sections before deferred user blocks, then
  recompute the runtime closure from actual assembler references and emit
  shutdown-only runtime sections, with exit last. Preserve shared runtime
  sections and never duplicate their bodies. Do not infer dependencies from
  machine operand names.
- **Must:** preserve ordinary emission for linked units, software x87
  (whose assembler sink has emission-order dependencies), and functions
  containing opaque control flow or deferred far-thunk registration.
- **Should:** run a numbered early-END scenario in both optimizer modes for
  every dialect; test physical separation and cross-region fallthrough.
- **Won't:** force alignment padding on 16-bit images or split opaque
  runtime sections into arbitrary instruction ranges. Runtime sections shared
  across phases stay ordinary. Temporal-profile classification is future work.

## Acceptance scenarios

- Given a branch to process termination and a branch to ordinary procedure
  return, when optimized selection runs, then the termination block is last
  and control-flow targets are unchanged.
- Given the same function without optimization or with opaque control flow,
  when selection runs, then its original reverse-postorder layout is retained.
- Given selected DOS runtime sections, when optimized trimmed emission runs,
  then exit is last and the selected section set is unchanged.
- Given a program that terminates early and skips later output, when compiled
  and executed in either optimizer mode, then only its pre-termination output
  is observed.

- Given a hot block that falls through into a shutdown block, when the
  latter is deferred, then an explicit jump preserves the original edge.
- Given runtime sections needed exclusively by deferred code, when the
  ordinary runtime is emitted first, then those sections are emitted only
  once, after the deferred code, while shared sections remain ordinary.

- Given a direct helper called exclusively from shutdown, when the final
  call graph is closed, then its entry and complete body are placed in the
  shutdown region. If an ordinary path calls that helper too, it stays warm.
- Given a staged vintage compiler or interpreter, when its shutdown fixture
  and both native optimizer modes run, then RESULT.TXT is byte-identical
  (no newline normalization).

Reference: LLVM's [BasicBlockSections](https://llvm.org/docs/doxygen/BasicBlockSections_8cpp_source.html)
documents the general cold-block placement principle. The implementation here
uses the repository's existing explicit CFG and assembler section boundaries;
no external code or dependencies are incorporated.
