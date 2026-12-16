# O0318 — NUMA-aware partitioning

| | |
|---|---|
| **Status** | ✅ Implemented — conservative hosted C/LLVM slice, via O0311 |
| **Stage** | Runtime + mid-end |
| **Source** | `Ir/Analysis/IrLoopDependenceAnalysis.cs`, `Ir/Passes/ParallelLoopVersioning.cs`, `runtime/pbc_parallel.c` |
| **Tests** | `ParallelLoopVersioningTests`, `CBackendTests` |
| **Related** | [O0311](O0311-parallel-loop-versioning.md), [O0327](O0327-data-transposition.md), [O0174](O0174-target-cost-models.md) |

## Contract

On a multi-socket host, workers should process the slice of the data that lives
in their own node's memory. This first slice reuses O0311's dependence proof,
outlined helper, opt-in and sequential version; DOS never invokes it.

- **Must:** preserve each logical iteration and its observable effects exactly
  once. A candidate must satisfy O0311 and access only a single ordinary
  zero-initialized global array, with every access covering exactly one whole
  element at byte offset `ordinal * elementBytes`, for the full array. Require
  at least 64 KiB of storage and fixed-width integer or IEEE scalar elements.
  Device accesses, unknown addresses, multiple arrays, non-unit byte strides,
  partial ranges and smaller arrays retain the ordinary O0311 path.
- **Must:** pass the array base and element width to the hosted runtime, without
  changing the callback or the sequential version.
- **Must:** on Linux with OpenMP affinity enabled and multiple places, partition
  by actual virtual memory page boundaries. Prefer a worker on the current
  resident node when the kernel can report it; assign unknown/unavailable pages
  to balanced contiguous worker slices. The normal stores of that worker first
  touch previously unallocated pages under the host's local allocation policy.
  Never zero, migrate or otherwise modify existing storage outside the callback.
- **Must:** fall back to ordinary O0311 scheduling on unsupported hosts,
  disabled affinity, incompatible alignment, insufficient pages, more than 65,536 pages or allocation
  failure. Without OpenMP the sequential version remains selected.
- **Should:** use OpenMP's affinity policy and Linux's page-location query
  without a new link-time dependency. Locality is advisory, not a guarantee
  against OS migration, memory pressure or externally chosen memory policies.
- **Could:** extend the proof to multiple co-partitioned arrays and dynamic storage.
- **Won't:** introduce a DOS thread or allocator ABI, migrate existing pages,
  or change the language-visible allocation/initialization semantics.

## Observable behavior

- Given a sufficiently large, independent full-array loop, when versioned,
  then its parallel edge calls the NUMA runtime with the exact base and width
  and the original sequential edge remains intact (C and LLVM).
- Given an incomplete or incompatible access pattern, when versioned, then
  it retains the existing ordinary parallel or sequential path.
- Given an odd-sized, potentially unaligned array and a nonzero start or
  descending induction, when the runtime runs, then every ordinal executes
  exactly once and values agree with a sequential oracle. When affinity is
  active and the page query is unavailable, the page slices still do not split
  an element or assign the same page to multiple workers.
- Given no OpenMP or no usable affinity, when the runtime runs, then it
  produces the same results without depending on NUMA facilities.

## Hosted usage

Use the O0311 build/link instructions. On a NUMA host, enable affinity before
starting the executable, for example:

```sh
OMP_PLACES=numa_domains OMP_PROC_BIND=spread ./prog
```

A fixed OpenMP team and stable places favor locality across repeated loops.
The Linux default local allocation policy normally places newly written pages
near the worker that first touches them. A previously touched page is queried,
not reinitialized; a page shared with unrelated storage at an array boundary
may already reside elsewhere.

## References

- [OpenMP 5.2 OMP_PLACES](https://openmp.org/spec-html/5.2/openmpsu281.html)
  and [worksharing loops](https://www.openmp.org/spec-html/5.2/openmpse66.html).
- [Linux NUMA memory policy](https://docs.kernel.org/admin-guide/mm/numa_memory_policy.html).
- [Linux move_pages(2)](https://man7.org/linux/man-pages/man2/move_pages.2.html)
  (query-only mode; no libnuma dependency).

Original implementation based on these public API/behavioral specifications;
no external implementation code is copied.
