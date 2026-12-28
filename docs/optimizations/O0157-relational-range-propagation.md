# O0157 — Relational range propagation

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | `Ir/Analysis/IrRangeAnalysis.cs` — `WalkRelations`, `ProjectRelations`, `DecideRelation`, `Offset` |
| **Gate** | `--optimize` |
| **Verified by** | `RelationalRangePropagationTests`, `OffsetRelationTests`, `BackendDialectDifferentialTests`, `RELRANGE.BAS` |
| **Stage** | SSA mid-end |
| **Related** | [O0016](O0016-value-fact-analysis.md), [O0097](O0097-repeated-comparison-elimination.md), [O0117](O0117-bounds-check-merging.md) |

## The idea

The value lattice tracks each variable **independently**: an interval, its known
bits, its congruence. What it cannot express is a *relation* — `x < y`,
`i <= n`, `p <> q` — even though relations are what most useful proofs need.

The payoff is concrete: `FOR i% = 0 TO n%` with a preceding `IF n% <= UBOUND(a)`
proves every `a(i%)` in range, but only if the analysis can carry `i% <= n%` and
`n% <= UBOUND` at the same time.

## Applies to

```basic
$ERROR BOUNDS ON
DIM a%(0 TO 99), i%, n%
IF n% <= 99 THEN
  FOR i% = 0 TO n%
    a%(i%) = i%              ' provably in bounds — but only via n%
  NEXT
END IF
```

## Specification

- **Must:** represent dominating integer comparisons as sparse difference constraints
  (`x - y <= 0`, or `<= -1` for strict order). True and false edges contribute
  the predicate and its complement respectively; equality contributes both
  directions. Direct disequality can decide equality but is not an interval.
- **Must:** compose constraints transitively in both directions and project them
  onto the existing intervals. `i% <= n%` plus `n% <= 99` gives `i% <= 99`.
  The existing phi fixpoint evaluates incoming expressions at their predecessor,
  so the latch receives the same bound and can preserve the lower endpoint if
  the increment fits its type. Comparisons consume the same relation facts.
- **Must:** only combine facts that dominate the query, with identical native
  integer interpretation and representable intervals (widths 2–63). A join
  without a dominating proof remains unknown. Relations name actual SSA values;
  never substitute a wrapped arithmetic expression for a different SSA value.
  Arithmetic and casts continue to use O0016's fit checks.
- **Must:** decide `x + C` or `x - C` against `x` itself from `C`'s sign when
  `x`'s interval keeps the sum inside its type (#1008). That is the one affine
  relation the pb36 edge-safe FOR guard `limit + step < limit` asks; for a limit
  like `LEN`, at most 32 767, the guard folds and the loop's edge-safe copy goes.
  A sum that may wrap, or any other operation, stays undecided.
- **Should:** bound the sparse walk's work; stopping early loses precision only.
- **Could:** recover relations common to multiple incoming edges and derive
  further affine equalities from non-wrapping arithmetic in future extensions.
- **Won't:** introduce a dense octagon solver, floating-point relations, or
  cross-signedness reinterpretation in this pass.

## Observable behavior

- Given `x < y` and `y <= z` on dominating edges, when querying `x < z`,
  then it is true and `x >= z` is false even with overlapping intervals.
- Given a guarded loop over an unknown limit at most 99, when optimized,
  then its in-range subscript check is removed; without the guard it stays.
- Given a false edge, equality, or direct disequality, when querying its
  consequences, then only consequences of that edge are folded.
- Given `FOR k& = 1 TO LEN(s$) STEP 2` under pb36, when optimized, then the loop
  has no edge-safe copy; `FOR k& = 1 TO n& STEP 2` over an unknown `n&` keeps it.
- Given a join, incompatible signedness, or possibly wrapping increment,
  when a proof is missing, then the comparison or runtime check stays.
- Given the same program in faithful and optimized modes, then observable
  output and runtime errors must agree.

## References

Antoine Miné, [A New Numerical Abstract Domain Based on Difference-Bound
Matrices](https://arxiv.org/abs/cs/0703073), describes difference constraints
and closure by weighted paths. The implementation is independently derived
from that mathematical model and the existing SSA interval analysis; no external
implementation code is copied.
