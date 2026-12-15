# O0316 — Parallel loop collapse

| | |
|---|---|
| **Status** | ✅ Implemented — conservative two-level hosted slice, explicit O0311 opt-in |
| **Stage** | Mid-end, alongside O0311 |
| **Source** | `Ir/Passes/ParallelLoopVersioning.cs`, `Ir/Passes/LoopInterchange.cs` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/ParallelLoopCollapseTests.cs`, `PowerBasic.Compiler.Tests/Ir/CBackendTests.cs`, `PowerBasic.Compiler.Tests/Backend/BackendDialectDifferentialTests.cs` |
| **Related** | [O0122](O0122-loop-interchange.md), [O0311](O0311-parallel-loop-versioning.md), [O0172](O0172-loop-dependence-analysis.md) |

## The idea

A nest of loops whose individual trip counts are too small to divide among
workers becomes **one** flattened iteration space with the product of the counts
— enough work to schedule.

```
FOR y = 0 TO 3 : FOR x = 0 TO 3     ->     FOR k = 0 TO 15
```

with `y = k \ 4` and `x = k MOD 4` — both cheap when the extent is a power of
two ([O0004](O0004-strength-reduction.md)).

## Conceptual example (below the current profitability floor)

```basic
FOR y% = 0 TO 3
  FOR x% = 0 TO 3
    a%(x%, y%) = x% + y%
  NEXT
NEXT
```

## What it needs

- Rectangular bounds (the inner limit must not depend on the outer counter) and
  independence across the whole collapsed space
  ([O0172](O0172-loop-dependence-analysis.md)).
- Both counters' **post-loop values** reconstructed exactly, as for every loop
  transform.
- The index arithmetic must not cost more than the scheduling gains — which for
  non-power-of-two extents means a divide per iteration unless
  [O0056](O0056-reciprocal-division.md) is available.

## Implementation contract

- **Must:** with the existing hosted parallel opt-in, recognize perfect two-level
  rectangular constant counted nests whose individual counts are below O0311's
  floor but whose product reaches it. Schedule the product through the existing
  guarded runtime ABI, retaining the original sequential nest.
- **Must:** reuse the O0122 two-counter affine memory proof; reject unknown
  aliasing, overlapping writes, calls, trapping instructions, unsupported
  captures, irregular control flow and wrapping counter arithmetic. Only
  proven in-bounds accesses to fixed global objects are eligible.
- **Must:** reconstruct each counter from its own signed start and step and
  preserve observable final counters (including the usual mem2reg inner carrier).
  Decline unsupported escaping values or exit phis rather than speculate.
- **Should:** use cheap power-of-two index decomposition; for other extents
  compute the quotient once and derive the remainder from it.
- **Could:** extend to deeper nests, more general dependence proofs and a
  target-specific profitability model later.
- **Won't:** enable threads on native targets, change the runtime ABI or add
  dependencies.

Given independent short rectangular loops, when their combined trip count
reaches the runtime floor, then the parallel branch schedules each logical
iteration once and the false branch still executes the original nest.
Given overlapping writes or insufficient work, when the pass runs, then it
leaves the nest alone. Given live final counters, both paths must expose the
same final values.

Reference: [OpenMP 5.2, collapse](https://openmp.org/spec-html/5.2/openmpsu30.html)
and [loop iteration spaces](https://openmp.org/spec-html/5.2/openmpsu29.html).
The logical iteration-space semantics are used as specification material;
no external implementation code is copied.

The hosted opt-in pipeline removes unused mem2reg carriers before matching.
The C execution regression compares the sequential bytes and final counters
against the guarded fallback and a test scheduler invoking callbacks in reverse
ordinal order. The native dialect fixture compares the output in both optimizer modes and
checks final counters against a constructed expected result. The tests do not
claim to measure OpenMP speedup or thread scaling.
