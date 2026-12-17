# O0365 — Maximum weighted fall-through

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Layout |
| **Source** | `Emit/PostLinkLayout.cs`, `Emit/MaximumWeightedFallThrough.cs`, `Emit/Linker.cs` |
| **Verified by** | `PostLinkLayoutTests` — competing chains, wide counts, ties, exact/greedy boundary and linked-image report |
| **Related** | [O0364](O0364-hot-path-block-chaining.md), [O0094](O0094-branch-inversion.md), [O0406](O0406-layout-assertion-battery.md) |

## The idea

State the layout problem as an objective rather than a heuristic: choose the
block order that **maximizes the execution-weighted number of fall-through
edges**. Every edge that becomes a fall-through is a taken transfer removed —
which on an 8086 is a prefetch-queue flush avoided, and on a modern core a
branch not predicted.

It is the metric that makes layout measurable
([O0406](O0406-layout-assertion-battery.md)) rather than a matter of taste.

## What it needs

- Edge weights ([O0268](O0268-profile-collection.md)).
- An ordering algorithm; the problem is NP-hard in general, so the greedy chain
  of [O0364](O0364-hot-path-block-chaining.md) is the practical approximation.
- The **weighted fall-through ratio** exposed as a reportable statistic, so a
  layout change can be judged rather than assumed.

## Contract

**Must:** given a fragment-aware function and its validated directed edge
counts, keep entry #0 first and every block exactly once. Score an order by
the sum of counts of edges whose target immediately follows their source
and whose terminal control can be rewritten as a fall-through. Preserved
switch/dispatch transfers cannot fall through and contribute only to the
ratio denominator.
Divide by the sum of all observed CFG edge counts for that function (including
backedges and self-edges); zero total gives ratio zero. Missing counts are
zero. Accumulated scores must not saturate at 64 bits.

Given at most 12 blocks, find a globally maximal score among entry-first
orders by subset dynamic programming. For larger functions retain the existing
weighted-chain approximation; never replace the original order unless the
candidate strictly improves the objective. Equal scores retain the original
layout, or the existing greedy candidate if it is already optimal.
Unobserved functions are not reordered. Stale edges retain existing rejection.

**Should:** expose per-function original and selected weights, total weight,
and ratios via the planner and final linked image. The report concerns
eligible adjacent CFG edges, not measured CPU cycles; branch realization and relocation
remain the responsibility of the existing rewriter.

**Could:** improve the large-function heuristic in future.
**Won't:** add profile collection, CLI options, or new dependencies here.

### Given / when / then

- Given competing chains where the heaviest individual edge prevents two
  collectively heavier adjacencies, when planned, then the small-function
  optimum wins and the reported ratio reflects the selected order.
- Given equal or zero scores, when planned, then existing bytes/order remain
  unchanged; given large weights, then the objective compares their exact sums.
- Given a preserved indexed dispatch, when planned, then its edge counts
  contribute to total weight but cannot earn fall-through weight.
- Given a larger function, when planned, then the bounded greedy fallback
  never regresses the original score.
- Given a selected order, when linked, then the existing rewriter realizes
  branches and relocations without changing program behavior.

Reference: Pettis and Hansen, *Profile Guided Code Positioning* (PLDI 1990),
https://doi.org/10.1145/93542.93550. The objective and bounded subset search
are independently implemented; existing repository chaining is reused.
