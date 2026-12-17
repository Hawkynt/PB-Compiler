# O0314 — Task-graph extraction

| | |
|---|---|
| **Status** | ✅ Implemented — conservative hosted C/LLVM first slice; explicit `--parallel-loops` opt-in |
| **Stage** | Whole-program, before the hosted middle end |
| **Source** | `Ir/Passes/TaskGraphExtraction.cs`, `Ir/Passes/TaskLoopRegions.cs`, `Ir/Analysis/IrLoopDependenceAnalysis.cs`, `runtime/pbc_parallel.c` |
| **Verified by** | `TaskGraphExtractionTests`, `CBackendTests` |
| **Related** | [O0161](O0161-function-summaries.md), [O0171](O0171-alias-analysis.md), [O0311](O0311-parallel-loop-versioning.md) |

## The idea

Independent calls or loop regions run concurrently. The compiler builds a task
graph from the **mod/ref summaries** ([O0161](O0161-function-summaries.md)):
two calls that touch disjoint memory and have no ordering effects can be issued
in parallel.

## Applies to

Adjacent direct SUB calls with proven disjoint writes, including calls with
BYREF actuals that name statically known elements of ordinary integer globals.
A callee may also access a constant offset from such an argument. For example,
two calls operating on disjoint fixed ranges of one global array can be batched.
Two consecutive canonical counted-loop regions can also be outlined as whole
sequential tasks when their global memory footprints are disjoint. Unlike
O0311, each task runs its own iterations in their original order; the hosted
pipeline excludes these outlined regions from O0311 to avoid nested worker teams.
Unknown/dynamic descriptors remain future extensions.

## What it needs

- Precise mod/ref and alias information — the whole difficulty. Without it every
  pair of calls appears dependent, and with it the analysis is mostly done.
- **Ordering effects** count as dependencies: `PRINT`, file I/O, `TIMER`,
  `SOUND` and error handling all impose an order the program can observe, so the
  independence test is stricter than memory disjointness alone.
- A host runtime, and the same opt-in caution as the rest of this family.

## Requirements and acceptance (hosted first slice)

- **Must:** under the existing explicit `--parallel-loops` opt-in, extract
  adjacent direct SUB calls in a basic block into independent task batches.
  Every batch executes exactly once and joins before subsequent instructions.
  Without OpenMP, execute the same calls sequentially in source order.
- **Must:** use O0161's mod/ref summary and refine it to typed accesses; add
  a dependency for any possibly aliasing pair with at least one write.
  Read/read overlap is not a dependency. Unknown effects, escaping/unknown
  pointers, external/indirect calls, recursion, error handlers and assembly
  are barriers, not evidence of independence.
- **Must:** restrict the initial proof to terminating, straight-line,
  void procedures and their equally proven direct callees. Pointer actuals
  must resolve to in-bounds global elements; integer actuals must be constants.
  Resolve formal pointer roots at the call site before checking dependencies.
  Accept only non-trapping integer operations and ordinary typed integer
  global accesses (including in-bounds constant element/byte offsets).
  Reject unproven instructions, floating-point state and calls with results.
  The caller's other instructions delimit task regions, except rematerializable
  constant global address calculations. No caller-local SSA state is captured.
- **Must:** recognize consecutive constant-count, single-entry/single-exit
  loops with no intervening work, using O0172's affine in-bounds memory
  footprints. Each loop has a wrap-free terminating counter, no observable
  effects beyond its global integer accesses, no captured local values and no
  escaping SSA results. Conflicting footprints, unknown ranges or effects,
  taken block addresses and observable counters keep the original loops.
- **Must:** retain sequential execution on every non-opted-in target; both
  hosted optimizer modes use the same legality check.
- **Should:** preserve source order between batches and reuse O0311's
  existing `rt_parallel_for` ABI and implicit join. An ordinal selects one
  call in an outlined helper; no closure or additional runtime dependency.
- **Could:** extend precise summaries to dynamic BYREF ranges, captures and more general control-flow regions.
- **Won't (this slice):** speculate on unknown aliases, reorder observable
  I/O, introduce a general-purpose scheduler or parallelize native DOS.

### Observable behavior

- Given two or more adjacent calls whose proven accesses do not conflict,
  when extraction runs, then one joined runtime dispatch replaces the calls,
  each call remains represented exactly once in the helper, and IR verifies.
- Given a flow, anti- or output dependence, unknown callee, or intervening
  instruction, when extraction runs, then that dependency/barrier remains
  in source order; no batch crosses it.
- Given the same eligible module with opt-in disabled, when the hosted
  pipeline runs, then no task dispatch is emitted.
- Given an eligible batch, when emitted to C/LLVM, then the existing
  variadic runtime callback ABI is used; execution with and without OpenMP
  must preserve the sequential result.

- Given two calls to the same BYREF procedure at distinct known elements,
  when extraction runs, then the helper reconstructs each original address;
  equal addresses or an unknown/out-of-bounds actual keep source order.

- Given adjacent canonical loops with disjoint global footprints, when
  extraction runs, then each entire loop executes once as a joined task, with
  its own iteration order preserved. Given a possible cross-loop dependence,
  neither loop is outlined.

References: [LLVM Mod/Ref](https://llvm.org/docs/AliasAnalysis.html) (conservative
call-site memory dependencies) and [OpenMP 5.2 worksharing-loop semantics](https://www.openmp.org/spec-html/5.2/openmpse66.html)
(implicit barrier, once-per-iteration execution). Original implementation
using the repository's IR and runtime; no external implementation copied.
