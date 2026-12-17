# O0172 — Loop dependence analysis

| | |
|---|---|
| **Status** | ✅ Implemented — bounded SIV/MIV analysis and rectangular-nest direction vectors; unsupported cases remain conservative |
| **Stage** | Analysis infrastructure |
| **Source** | `Ir/Analysis/IrLoopDependenceAnalysis.cs`, `Ir/Analysis/IrAffineDependenceSolver.cs`, `Ir/Analysis/IrNestedLoopDependenceAnalysis.cs` |
| **Tests** | `LoopDependenceAnalysisTests`, `NestedLoopDependenceAnalysisTests`, `SelfDifferentialTests`, `tests/diff/LOOPDEP.BAS` |
| **Related** | [O0171](O0171-alias-analysis.md), [O0122](O0122-loop-interchange.md), [O0123](O0123-loop-distribution.md), [O0026](O0026-auto-vectorization.md) |

## Completion specification

**Must:** Solve bounded single-index equations for unequal, zero and negative
strides, retaining the existing byte-width and distance contract. Provide a
direction-vector query for rectangular counted nests (outermost to innermost),
including multiple independent induction variables and mixed coefficients.
A result is complete only when all relevant memory pairs and directions have
been decided; unsupported control, unknown roots, arithmetic wrap or exhausted
work/output budgets must never imply independence.

**Should:** Reuse the counted-loop matcher, natural-loop forest, alias and
affine-range checks. Use interval and GCD disproval before bounded integer
search. Use exact integer arithmetic for the solver itself.

**Could:** Improve precision for very large nests through further pruning.

**Won't:** Change the loop transformations, analyze triangular/variable-trip
nests or introduce runtime alias checks in this analysis-only change.

### Observable behavior

- Given unequal affine strides with a bounded integer solution, when a loop
  is analyzed, then the actual signed iteration distances and memory-order
  kinds are reported; when there is no bounded solution, the result is complete
  and independent.
- Given a rectangular nest with accesses in its innermost body, when analyzed,
  then each feasible conflict direction is oriented in original lexicographic
  execution order, including vectors such as `(<, >)`.
- Given overlapping multi-byte accesses, descending counters or zero
  coefficients, when analyzed, then directions are based on iteration ordinals
  and byte intervals, not numeric counter order or element starts.
- Given unproved affine arithmetic, ambiguous same-iteration order, unsupported
  nesting or exhausted analysis budget, when queried, then the analysis must
  remain incomplete rather than report a false independence proof.

## The idea

Whether two array accesses from **different iterations** can touch the same
bytes — and if so, in which direction — is the fact that decides whether a loop
may be vectorized, interchanged, distributed, fused, tiled or skewed. It is the
analysis layer that keeps those transformations from substituting a syntactic
"looks independent" test for a legality proof.

The analysis expresses each address as an affine function of the iteration
ordinals and solves or disproves the integer overlap equations:

1. Ask [O0171](O0171-alias-analysis.md) whether the underlying objects are
   already disjoint.
2. Recognize wrap-free byte addresses of the form
   `base + sum(stride[k] * ordinal[k]) + constant`.
3. Solve a single-axis equation using extended GCD and the integer parameter
   interval imposed by the two iteration bounds. The single-loop API retains
   exact finite distances (and the nearest witnesses for overlapping
   loop-invariant accesses).
4. For nested loops, test each direction vector using signed interval and GCD
   disproval. Enumerate the remaining bounded dimensions and solve the most
   expensive axis arithmetically, also constraining the sink-minus-source
   ordinal to the requested direction.
5. If any relevant equation remains unresolved, report incomplete rather than
   guessing.

The byte-range overlap equation for addresses `A` and `B` with widths
`wA` and `wB` is `1-wA <= A-B <= wB-1`. Its coefficients use iteration
ordinals, so negative and non-unit counter steps are naturally represented.
The solver uses arbitrary-precision integers for the equation itself; it does
not assume that products in a proof fit the target machine type.

That last point is part of the API contract: a consumer may use known
`Flow`/`Anti`/`Output` dependences for diagnostics or costing, but may only infer
independence from an empty dependence list when `IsComplete` is true.

## Applies to

```basic
DIM i%, a%(0 TO 999)
FOR i% = 1 TO 999
  a%(i%) = a%(i% - 1) + 1     ' distance-1 flow dependence
NEXT

FOR i% = 0 TO 998
  a%(i%) = a%(i% + 1) + 1     ' distance-1 anti-dependence
NEXT
```

For the first loop the store in iteration `i-1` supplies the load in iteration
`i`, so the analysis records a loop-carried `Flow` dependence with distance 1.
For the second, the load must precede the store performed by the next iteration,
so it records an `Anti` dependence with distance 1. A future vectorizer may have
a legal strategy for some anti-dependences; the important point is that the
middle end now describes the constraint instead of erasing it.

## Width matters

The analysis works on byte ranges, not merely element starts. For example, a
16-bit store through `base + i` overlaps the same store from the next iteration:

```text
iteration i:       [ byte i ][ byte i+1 ]
iteration i+1:              [ byte i+1 ][ byte i+2 ]
```

That is a distance-1 output dependence even though the two start addresses are
different. This is the same correctness boundary that made the shared O0171
alias oracle width-aware.

## What is recognized

The loop itself currently uses the repository's shared `CountedLoop` matcher:
one canonical integer phi per dimension, constant start/step/limit, one
preheader and one latch. The nest query also uses the natural-loop forest and
requires memory accesses in the innermost body and no unrecognized cycles.
Within it, an address expression may contain:

- the canonical counter;
- integer constants;
- `ADD` / `SUB`;
- multiplication by a loop-invariant constant;
- left shift by a constant;
- signed extension;
- truncation only when the whole value range proves that no bit changes.

Every supported intermediate arithmetic instruction must stay inside its signed
IR type for every iteration. If `i * 4000` can wrap an `i16`, it is **not** treated
as the mathematical affine function `4000*i`; the pair stays unknown. This is
required because PB integer wrapping is observable and a wrapped subscript does
not obey the affine equation the dependence test would otherwise solve.

## Querying the analysis

- `Analyze(fn, header)` retains the single-loop distance API. It does not
  pretend that a nested loop is one-dimensional; use `AnalyzeNest` for that.
- `AnalyzeNest(fn, outerHeader)` returns headers, trip counts and dependence
  direction vectors in outermost-to-innermost order. The first non-equal
  component of every carried dependence is `Less`; later components may be
  `Greater`. This is the original execution order, regardless of counter sign.
  A self-access does not produce an all-equal edge.
- `IrNestedLoopDependenceAnalysis.MayReverseAdjacent` is the arbitrary-rank,
  wildcard-component query O0122 uses for adjacent-dimension swaps; equal
  coefficients are solved within a fixed work budget, otherwise the
  interval/GCD bounds conservatively report possible overlap.
- Both APIs require `IsComplete` before an absent edge or direction can be
  used as a legality proof. Address conflicts are overapproximated across
  conditional paths; equality across distinct blocks remains incomplete
  without same-iteration statement ordering.

## Conservative limits

- Rectangular nests of up to six dimensions are supported. Sibling loops,
  variable trip counts, early exits, irreducible cycles and memory accesses in
  loop-control blocks are not modeled as rectangular iteration domains.
- The exact search has a budget of 4,096 steps per direction query, and the
  single-loop distance set is capped at 65,536 distinct distances. Exhausting
  either budget returns an incomplete result, never independence.
- A pointer-producing instruction executed inside the loop is conservatively
  considered loop-varying. Dynamic-array bases loaded inside the body remain
  unknown until pointer-value invariance is proved.
- Calls and special device accesses with unmodeled memory effects are barriers.
- A complete result is a memory-dependence fact, not a proof of scalar SSA,
  exception, or profitability legality for a transformation.

The NUnit tests compare exact distances and small mixed-coefficient direction
queries against exhaustive byte-range enumeration. The differential fixture
compares both explicit optimizer modes with each staged vintage oracle;
self-differential tests cover every supported dialect, including dialects
without a staged oracle.

## Why this comes before interchange / tiling

[O0122](O0122-loop-interchange.md), [O0124](O0124-loop-tiling.md), loop
distribution/fusion and an IR vectorizer all need the same answer: whether
changing iteration order changes an observable memory order. Keeping the answer
in one analysis prevents each transformation from growing its own subtly
different alias/dependence matcher.

## Reference model

LLVM's `LoopAccessAnalysis` likewise separates memory legality from
profitability, uses underlying-object alias information before dependence
reasoning, and leaves unresolved pointer relations to conservative handling or
runtime checks. LLVM's general [DependenceAnalysis](https://llvm.org/docs/doxygen/DependenceAnalysis_8cpp.html)
contains the classical GCD, SIV and Banerjee-family tests (Apache-2.0 with LLVM
exception). It is a design reference only; the bounded integer solver and
IR integration are independently written, with no imported code or dependency.
