# O0313 — Parallel prefix scan

| | |
|---|---|
| **Status** | ✅ Implemented — integer SSA formation and conservative hosted C/LLVM worker splitting via [O0311](O0311-parallel-loop-versioning.md) |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/ParallelPrefixScan.cs`, `Ir/Passes/ParallelPrefixScan.Hosted.cs`, `runtime/pbc_parallel.c` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/ParallelPrefixScanTests.cs`, `PowerBasic.Compiler.Tests/Ir/CBackendTests.cs`, `PowerBasic.Compiler.Tests/Backend/HostedPipelineParityTests.cs` |
| **Related** | [O0119](O0119-reduction-recognition.md), [O0312](O0312-parallel-reduction.md), [O0134](O0134-recurrence-shortening.md), [O0172](O0172-loop-dependence-analysis.md) |

## The idea

A cumulative sum — `t(i) = t(i-1) + a(i)` — looks strictly sequential, but it is
a **scan**, and a scan parallelizes in two passes: each worker computes the
reduction of its slice, the slice offsets are combined, then each worker applies
its offset while computing its local scan.

## Applies to

```basic
DIM i&, t&(0 TO 2048), a&(0 TO 2048)
FOR i& = 1 TO 2048
  t&(i&) = t&(i& - 1) + a&(i&)
NEXT
```

## Implemented IR layer

`ParallelPrefixScan` recognizes the straight-line counted-loop form through
[O0172](O0172-loop-dependence-analysis.md). The store of `t(i)` must be the
source of the loop's **only** carried memory dependence, the read of `t(i-1)`
must be its sink, and the dependence distance must be exactly one.

For fixed-width integer `+`, `*`, `AND`, `OR`, and `XOR`, the pass replaces the
per-iteration previous-element load with a loop-carried SSA phi:

```text
before                              after
------                              -----
previous = load t[i-1]              scan = phi(seed, next)
next = previous + a[i]              next = scan + a[i]
store next, t[i]                    store next, t[i]
```

`seed` is not an invented identity. It is one preheader load of the exact memory
location that the original first iteration would have read; the loop counter in
that address expression is replaced by its proven initial value. Every arithmetic
operation and every intermediate store therefore remains in sequential order.
The transformation removes one dependent memory load per iteration while making
the scan recurrence explicit for later vector or hosted parallel lowering.

The pass declines when O0172 is incomplete, when another carried memory edge is
present, when the previous-element load has additional memory ordering constraints,
or when the address cannot be materialized safely in the preheader.

## Exact arithmetic semantics

The implemented operators are associative over PB's fixed-width integer bit
patterns. In particular, integer addition and multiplication retain modular wrap;
forming the phi does **not** reassociate or remove any per-element operation, so
every stored prefix value is unchanged even when intermediate arithmetic wraps.

Floating-point scans and subtraction are deliberately rejected. A worker
split would reassociate their operations, which is not valid under strict PB
floating-point semantics and is not algebraically valid for subtraction.

## Hosted worker contract

O0311's hosted opt-in and profitability guard are the entry point. After integer
recovery (when requested by the optimizing backend), mem2reg, literal folding
and straight-line CFG canonicalization, a module pass versions a counted
scan with a distinct input and output array. The original loop remains the
false branch of `rt_parallel_should_run`; no native DOS threading is introduced.
PB source `LONG` addition/subtraction may initially be represented as FP
arithmetic followed by an integer conversion. Without the existing opt-in
integer recovery, such scans remain sequential; genuinely integral IR can
be recognized without that recovery.

### Requirements (MoSCoW)

- **Must:** require complete O0172 proof of exactly one dependence, the
  distance-one store-to-previous-load flow. Require exactly two loads and one
  store, a single associative fixed-width integer update, no other observable
  effects or escaping SSA values, and no exit phi requiring a new incoming value.
- **Must:** prove that both input and output slices are forward contiguous,
  aligned, in-bounds typed integer storage, with a preceding output seed in
  the same object. Distinct known storage objects only; unknown aliasing,
  non-contiguous accesses and unsupported widths stay sequential.
- **Must:** use the original seed once, reduce each contiguous chunk in
  parallel, compute ordered chunk offsets, then scan each chunk from its
  offset in parallel. Unsigned arithmetic implements modular integer results.
  No OpenMP support means the original loop is selected.
- **Should:** bound scratch space independently of trip count and reuse O0311's
  runtime and 1024-trip threshold.
- **Could:** support other proven strides and richer input expressions later.
- **Won't:** reassociate floating point, introduce native threads, or speculate
  about unknown memory or observable post-loop counter values.

### Observable behaviour

- Given a large proven integer scan, when hosted parallel execution is enabled,
  then the guarded alternative writes exactly the seeded inclusive prefixes.
- Given fewer than 1024 iterations, overlapping/unknown storage, unsupported
  arithmetic, additional effects or an observable counter, then the original
  sequential loop is retained.
- Given a runtime with one worker or without OpenMP, then the sequential
  alternative runs. Given several workers and uneven chunks, every element
  still receives the same bit pattern as in the serial recurrence.
- Given the portable numbered BASIC XOR scan in any advertised dialect, the
  C backend's faithful and optimized hosted outputs must agree byte-for-byte
  and each printed prefix must match an independent integer reference. This
  supplements, rather than replaces, the vintage DOS compiler oracle.

## References

- [OpenMP 5.2, §5.6 `scan`](https://www.openmp.org/spec-html/5.2/openmpse28.html): normative inclusive/exclusive scan semantics and the
  restriction that cross-iteration dependences are limited to scan list items.
- Guy E. Blelloch, *Prefix Sums and Their Applications* (CMU-CS-90-190, 1990):
  all-prefix-sums definition and parallel scan construction.
- LLVM loop-vectorization legality/recurrence analysis: reference architecture
  for classifying loop-carried recurrences separately from arbitrary dependences.

No implementation code was copied or translated from those sources; the C# pass
is original and uses PB-Compiler's existing `CountedLoop` and O0172 analyses.
