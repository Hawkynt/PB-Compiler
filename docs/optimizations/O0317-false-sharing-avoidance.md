# O0317 — False-sharing avoidance

| | |
|---|---|
| **Status** | ✅ Implemented — hosted C/LLVM opt-in; refines the [O0312](O0312-parallel-reduction.md) reduction lowering |
| **Stage** | Data layout |
| **Source** | `Ir/Passes/FalseSharingAvoidance.cs`, `runtime/pbc_parallel.c` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/FalseSharingAvoidanceTests.cs`, `PowerBasic.Compiler.Tests/Ir/CBackendTests.cs`, `PowerBasic.Compiler.Tests/Backend/BackendDialectDifferentialTests.cs` |
| **Related** | [O0311](O0311-parallel-loop-versioning.md), [O0312](O0312-parallel-reduction.md), [O0326](O0326-cache-conflict-padding.md), [O0321](O0321-field-reordering.md) |

## The idea

Per-worker accumulators placed adjacently share a cache line, so every worker's
write invalidates every other worker's copy — the classic false-sharing
collapse, where adding threads makes the program slower. Padding each
accumulator to its own line fixes it.

## Applies to

Compiler-owned per-worker state of the hosted parallel lowering, not source
data. A BASIC declaration such as `DIM partial&(0 TO 7)` has observable
addresses and bounds and is **never** padded.

## How it refines O0312

O0317 adds no reduction lowering of its own. Its target is the classic case,
one partial accumulator per worker, and in the hosted back ends that is the
[O0312](O0312-parallel-reduction.md) lowering, `rt_parallel_reduce_<op>` in
`runtime/pbc_parallel.c`:

- **With OpenMP** the runtime folds through
  `#pragma omp parallel for schedule(static) reduction(op:result)`. OpenMP
  gives each thread a private, identity-initialised copy of `result` in that
  thread's own frame and combines the copies once at the end. Workers never
  write a shared partial array, so there is nothing to pad; a second padded
  slot array would only duplicate what the clause already guarantees.
- **Without OpenMP** `rt_parallel_should_run` always selects the retained
  sequential loop, and the runtime entry is itself a single-threaded fold.
  There is one accumulator and no other worker.

O0317 therefore pins the property instead of re-implementing it:

- `CBackendTests.FalseSharing_GivenReductionRuntime_ThenWorkerPartialsOccupyDistinctCacheLines`
  requires the runtime to keep the reduction clause and checks, with four
  OpenMP threads, that each thread's private partial lies on a different
  cache line of the hosted geometry. Should the runtime ever switch to a
  shared partial array, this test fails and the array must take its layout
  from `FalseSharingAvoidance`.
- `FalseSharingAvoidance.TryCreate(target, payloadBytes)` is the single
  layout policy for such compiler-owned slots: it aligns a slot to the
  target's cache line and rounds the stride up to whole lines. It declines a
  DOS-class target (16-bit pointers), an unknown or non-power-of-two line
  below 8 bytes, an empty payload and a stride that overflows `int`.
  `FalseSharingAvoidance.HostedTarget` is the current hosted policy:
  64-bit pointers, 64-byte lines.

DOS and native output are unchanged: the opt-in pass never runs on the native
pipeline, and `BackendDialectDifferentialTests` checks that a 1024-trip
reduction prints the same result in every dialect with and without the
optimizer.

## Contract

**Must:** never change user-declared array layout, bounds or addresses, and
never apply on DOS targets, which have no coherent multi-core cache.

**Must:** keep exactly one reduction lowering (O0312's). Worker partials stay
private to their thread; any compiler-owned shared per-worker slot array
takes alignment and stride from `FalseSharingAvoidance` and declines (stays
sequential) when the geometry is unknown or invalid.

**Should:** take the cache-line size from the target data-layout model
rather than infer it from a variable name.

**Could:** consume the policy from later hosted runtimes that keep shared
per-worker buffers, and from [O0326](O0326-cache-conflict-padding.md)'s
padding machinery.

**Won't:** pad source arrays, add a second reduction mechanism, or change
floating-point reassociation semantics.

### Acceptance scenarios

- Given a hosted cache line and payload size, when the layout is selected,
  then the slot is line-aligned and its stride covers the payload in whole
  lines, including payloads spanning more than one line.
- Given a DOS-class target, unknown or invalid geometry, or an invalid or
  overflowing payload, when the layout is requested, then none is selected.
- Given the O0312 runtime built with OpenMP, when four workers fold a
  reduction, then every worker's partial lies on its own cache line and the
  result matches the sequential sum.
- Given a large reduction in any dialect, when compiled for DOS with and
  without optimization, then the output is identical.

### References

- [OpenMP 5.2 reduction clause](https://www.openmp.org/spec-html/5.2/openmpsu52.html):
  private copies, identity initialisation and final combination.
- [Intel 64 and IA-32 Architectures Optimization Reference Manual, volume 1](https://cdrdv2-public.intel.com/814198/248966-Optimization-Reference-Manual-V1-049.pdf):
  false-sharing guidance, separate frequently written worker data by the
  target's cache-line granularity.

Original implementation based on these behavioural references; no external
implementation code or dependencies are imported.
