# O0315 — Pipeline parallelization

| | |
|---|---|
| **Status** | ✅ Implemented — conservative first slice; hosted C/LLVM only, explicit `--parallel-loops` opt-in |
| **Stage** | Hosted mid-end, after mem2reg and before O0311 |
| **Source** | `Ir/Passes/PipelineParallelization.cs`, `runtime/pbc_parallel.c` |
| **Tests** | `ParallelLoopVersioningTests`, `CBackendTests.Pipeline_GivenPartialFinalChunk_WhenExecutedAsC_ThenMatchesSequentialOracle`, `BackendDialectDifferentialTests.Pipeline_GivenArrayTransform_WhenNative_ThenBothModesMatchSequentialOutput` |
| **Related** | [O0123](O0123-loop-distribution.md), [O0128](O0128-software-pipelining.md), [O0314](O0314-task-graph-extraction.md) |

## The idea

Producer, transformer and consumer stages of a loop run **concurrently**, with
buffering between them — the thread-level analogue of software pipelining
([O0128](O0128-software-pipelining.md)), which overlaps the same stages within
one instruction stream.

## Applies to

```basic
FOR i% = 0 TO n%
  raw$ = ReadRecord$(i%)     ' I/O bound
  parsed% = Parse%(raw$)     ' CPU bound
  CALL Store(parsed%)        ' I/O bound
NEXT
```

## Generalization requirements

- Loop distribution ([O0123](O0123-loop-distribution.md)) to separate the
  stages, and a dependence proof that the stages communicate only through the
  buffer.
- A buffering policy and its cost — too small and the stages serialize, too
  large and the memory traffic dominates.
- The ordering constraint: PB's I/O statements are observably ordered, so a
  pipeline may only reorder work that is not itself observable.

## Requirements and acceptance

- **Must:** On hosted C/LLVM with explicit parallel-loop opt-in, recognize a
  large, straight-line counted loop with one ordinary global-array load,
  a non-trapping integer transform and one ordinary global-array store.
  Require O0172 complete, no carried memory dependence, and in-bounds
  accesses to owned storage. Preserve the original loop as the fallback.
- **Must:** Outline producer, transformer and consumer callbacks. Transfer
  integer values through bounded runtime-owned buffers; process successive
  chunks in overlapping stages, without observing partially produced values.
  Every ordinal is processed exactly once, including a partial final chunk.
- **Must:** Never reorder observable I/O, calls, device access, uncertain
  aliasing, escaping SSA values or potentially trapping operations. Native
  targets do not select this runtime. Without OpenMP or enough work/workers,
  execute the original loop.
- **Should:** Reuse O0311's versioning shape and profitability threshold
  (1024 iterations). Use fixed 64-element chunks and three slots (at most
  192 signed 64-bit tokens), with a synchronization boundary between waves.
- **Could:** Extend stage extraction to multiple live values and more complex
  pure transforms after proving their effects and cost.
- **Won't:** Speculate about arbitrary calls, ordered I/O, floating-point
  exceptions, dynamic storage or loop-carried dependencies.

### Observable behavior

Given a large independent load/transform/store loop, when hosted parallel
versioning is enabled, then the original loop remains reachable and the
parallel branch calls three distinct stages. Given short or unsafe loops,
when the pipeline matcher runs, then it does not rewrite them. Given a
non-multiple of the chunk size, when the runtime drains the pipeline, then
the result is identical to sequential execution, including the final item.
Given native output or disabled parallel opt-in, then no pipeline runtime
call is introduced.

### References

- [OpenMP 5.2 sections and implicit barrier](https://www.openmp.org/spec-html/5.2/openmpse64.html)
- [oneTBB pipeline semantics](https://uxlfoundation.github.io/oneTBB/main/specification/source/algorithms/functions/parallel_pipeline_func.html)
  (bounded live tokens and ordered filters).

Original implementation based on these public semantics; no external source
code or third-party dependency is incorporated.

## Implemented slice

The pipeline recognizes an integer-array producer, a pure integer SSA
transform (add/subtract, bitwise operations, safe-width multiplication and
integer casts), and an integer-array consumer. Both storage roots must be
ordinary typed globals; affine addressing must prove aligned and in-bounds
access. All original body instructions must belong to these three slices.
Only 8/16/32-bit tokens are admitted; the callbacks widen them to a signed
64-bit transport and truncate back to the original width.

For wave `k` the three sections produce chunk `k`, transform chunk
`k-1`, and consume chunk `k-2` when those chunks exist. The barrier
between waves publishes completed writes and prevents reuse of a slot
before its consumer completes. The slots are distinct during a wave,
and the dependence proof excludes conflicting accesses across iterations.
There is no heap allocation or unbounded queue.

The guard and sequential branch are shared with O0311. For example, link
C output with `cc -std=c99 -O2 -fopenmp -I runtime prog.c
runtime/pbc_rt.c runtime/pbc_parallel.c -lm -o prog`.
Without OpenMP the sequential branch remains selected.
The cost threshold is deliberately a heuristic, not a measured speedup.

The example with arbitrary I/O calls above is illustrative of the general
optimization, not an accepted pattern: neither the calls' side effects nor
their order can be proven safe by this slice.
