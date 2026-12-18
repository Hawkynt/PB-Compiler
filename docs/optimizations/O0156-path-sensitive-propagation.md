# O0156 — Path-sensitive value propagation

| | |
|---|---|
| **Status** | 🟡 Partial — bounded path queries, consensus folding and guard versioning; `PATHPROP` has no off/on oracle lanes outside pb36 |
| **Source** | `Ir/Analysis/IrRangeAnalysis.cs`, `Ir/Passes/BasicBlockVersioning.cs`, `Ir/Passes/RangeCheckElim.cs` |
| **Tests** | `PathSensitivePropagationTests`, `BackendDialectDifferentialTests`, `tests/diff/**/PATHPROP.BAS` |
| **Stage** | SSA mid-end |
| **Related** | [O0016](O0016-value-fact-analysis.md), [O0045](O0045-ir-correlated-value-propagation.md), [O0107](O0107-branch-folding-through-phi.md) |

## The idea

At a merge, the lattice joins the incoming states and usually loses everything:
`x ∈ [0,9]` on one path and `x ∈ [100,109]` on the other becomes `[0,109]`, and
a later test against 50 can no longer be decided. Keeping the states **per
path** — up to a budget — preserves the facts that the join destroys.

The interval domain already refines per arm and joins at the merge
([O0016](O0016-value-fact-analysis.md)); this is about *not* joining where the
distinction still pays.

## Applies to

```basic
DIM mode%, x%
IF mode% THEN x% = 5 ELSE x% = 100
' ...
IF x% < 50 THEN PRINT "low" ELSE PRINT "high"     ' decidable per path
```

## Implementation

The shared range solver still computes the joined `[5,100]` interval. At a
versionable reconvergence, a separate memoized query resolves the phi to 5
on one edge and 100 on the other. The existing versioner materializes the
proven comparison result in each copy and ordinary CFG cleanup folds the
constant branch. Unknown contexts keep the original join.

When every retained predecessor context proves the same result, rangefold
can replace the comparison directly without cloning anything. Each path
resolves all its phi inputs consistently, evaluates bounded integer arithmetic,
and refines values using constant predicates on its selected edges. Separate
states are memoized per query, not cached in the global value lattice. A
backward walk stops before a reverse-postorder back edge and uses the
existing widened interval state at that boundary, so local diamonds within a
loop can benefit without unrolling or treating a loop-carried phi as constant.
An exhausted context or expression budget abandons the proof.

The native-dialect execution fixture compares optimizer modes, and the
PATHPROP programs exercise both branch outcomes and a correlated arithmetic
check in the staged vintage oracle batteries. PB36 uses the PB35 oracle;
no separate PB32 oracle is staged. PATHPROP agrees with every configured oracle,
but without a `modes:` sidecar only the pb36 lane runs it optimized.

## Specification

**Must:** retain separate integer interval states for the two incoming contexts
of a guarded reconvergence. Resolve each region-entry phi on its own edge;
evaluate subsequent phi, integer addition, subtraction and multiplication in
that same context. A comparison may become constant independently in each
context, even when the ordinary joined interval cannot decide it. Materialize
only proven guard outcomes using the existing basic-block versioning pass
([O0305](O0305-basic-block-versioning.md)); leave undecided contexts on the
original path.

**Must:** preserve SSA, side effects, operand widths and signedness. Unknown
values, unsupported expressions, exhausted budgets and ambiguous loop or
address-taken entries must not justify a rewrite. Do not remove executable
work merely because the guard result is known.

**Should:** reuse the shared interval operations and the widened range
fixpoint for values entering the region. Bound the analysis to two contexts,
four forward blocks, 32 instructions per copy and a fixed expression-query
budget; use the ordinary joined analysis outside those bounds. In particular,
do not enumerate iterations or carry path-local facts across a back edge.

**Must:** when a comparison has the same proven result on all retained paths,
fold it directly via rangefold without cloning. Walk backwards through at most
four predecessor contexts and sixteen blocks per context; retain the
correlation of every selected phi edge across successive merges. Refine scalar
integer ranges with constant comparisons on the selected conditional edges,
using the same signedness guards as the ordinary interval domain. If the context
budget overflows or any context is undecided or disagrees, do not fold.
At a loop/back-edge boundary, stop partitioning and use the widened shared
interval state for the values entering the suffix. This avoids treating the
first iteration as the only iteration, while allowing local diamonds within a
loop to benefit from the same bounded analysis.

**Could:** extend the domain to other pure integer expressions.

**Won't:** enumerate arbitrary traces, speculate memory operations, or
introduce a new CFG cloning mechanism.

## Observable behavior

- Given a diamond assigning 5 or 100 to a phi, when the join compares it
  against 50, then each copied guard is constant with the correct outcome.
- Given two correlated phis and arithmetic in a forward region, when a guard
  is decided separately for each incoming edge, then the original comparison
  can disappear after CFG cleanup without mixing the phi inputs.
- Given an unknown incoming value, when only one context is decided, then
  the other retains the general guard.
- Given a phi carrying an argument, when a selected edge constrains the
  argument's range, then its comparison can be proved within that context.
- Given arithmetic that wraps or a signedness mismatch, when the mathematical
  interval is not a valid proof of the bit-width result, then the guard stays.
- Given successive diamonds, when every retained context proves the same
  comparison, then rangefold replaces it without cloning; a fifth context or
  disagreement keeps the original comparison.
- Given a loop containing a local diamond, when its comparison is independent
  of the widened loop-carried values, then rangefold can still decide it.
- Given a cyclic entry, an unsupported expression, or a region beyond the
  budget, when the path query cannot prove a result, then it does not
  specialize that guard.

## References

- Mauborgne and Rival, *Trace Partitioning in Abstract Interpretation Based
  Static Analyzers* (ESOP 2005): https://www.di.ens.fr/~mauborgn/publi/esop05.pdf
- Existing O0016 interval transfer functions and O0305 region versioning
  provide the implementation primitives. No external implementation code
  is copied or required.
