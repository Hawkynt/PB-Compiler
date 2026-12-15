# O0372 — Shutdown code isolation

| | |
|---|---|
| **Status** | 🟨 Partial — structural x86-16 terminal-block and trimmed-runtime exit-section placement; whole-image phase clustering remains planned |
| **Stage** | Layout |
| **Source** | `Backend/ShutdownCodeIsolation.cs`, `Backend/InstructionSelector.cs`, `Runtime/DosRuntime.Core.cs`, `CodeGen/CodeGenerator.cs` |
| **Tests** | `ShutdownCodeIsolationTests` |
| **Related** | [O0370](O0370-startup-code-clustering.md), [O0367](O0367-exception-handler-outlining.md), [P0001](P0001-runtime-trimming.md) |

## The idea

Termination and cleanup — closing files, restoring the video mode, freeing the
heap, the `END`/`SYSTEM` path and the runtime's exit sequence — run **once, at
the end**. They belong on cold pages that never pollute normal execution.

For a trimmed image ([P0001](P0001-runtime-trimming.md)) this also groups the
runtime's own teardown with the program's, which is the natural pairing.

## What it needs

- The phase signal ([O0370](O0370-startup-code-clustering.md)) — and the
  structural shortcut that any block reachable only from `END`, `SYSTEM` or the
  runtime's exit is by definition shutdown code.
- Placeable fragments, including for the **runtime**, which today is emitted as
  whole sections ([P0001](P0001-runtime-trimming.md)) rather than as blocks.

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
  Shared cleanup may run during steady state. Whole-image grouping of
  shutdown-only procedures and runtime sub-blocks needs additional phase
  information and relocatable runtime fragments; this is not yet a full
  implementation of the roadmap.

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

Reference: LLVM's [BasicBlockSections](https://llvm.org/docs/doxygen/BasicBlockSections_8cpp_source.html)
documents the general cold-block placement principle. The implementation here
uses the repository's existing explicit CFG and assembler section boundaries;
no external code or dependencies are incorporated.
