# O0122 — Loop interchange

| | |
|---|---|
| **Status** | 🟡 Partial — rank-independent affine direction queries, adjacent interchange, closed carried values and target locality; the shapes under Still planned remain |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/LoopInterchange.cs`, `Ir/Analysis/IrNestedLoopDependenceAnalysis.cs` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/LoopInterchangeTests.cs`, `NestedLoopDependenceAnalysisTests`, `SelfDifferentialTests`, `tests/diff/LOOPINT.BAS` |
| **Related** | [O0062](O0062-loop-restructuring.md), [O0110](O0110-general-induction-variables.md), [O0172](O0172-loop-dependence-analysis.md) |

## The idea

Swapping the nesting order of two loops changes a strided traversal into a
contiguous one. PowerBASIC's documented multidimensional-array representation
is **column-major**: the first subscript varies fastest. For a correctly lowered
`a(i, j)`, an innermost `j` therefore strides by the first dimension while an
innermost `i` walks adjacent elements.

```basic
DIM a%(0 TO 99, 0 TO 99), i%, j%
FOR i% = 0 TO 99
  FOR j% = 0 TO 99
    a%(i%, j%) = 1           ' strided in PowerBASIC's column-major layout
  NEXT
NEXT
```

becomes

```basic
FOR j% = 0 TO 99
  FOR i% = 0 TO 99
    a%(i%, j%) = 1           ' first subscript now innermost
  NEXT
NEXT
```

when the dependence facts permit it.

## Implemented IR slice

`LoopInterchange` recognizes adjacent levels of a canonical rectangular nest:

- two or more `CountedLoop`s with constant, non-wrapping integer start/limit/step;
- a rectangular iteration space — the start/limit/step are constants and
  therefore cannot depend on an enclosing counter;
- a chain of nested loops with no other observable work between levels; a
  preheader may contain pure, trap-free computations invariant over the pair;
- the innermost body is a single-entry acyclic region, with every path reaching
  the inner latch and no other exits; conditional branches and body-local phis
  are allowed;
- no calls, inline assembly, integer/floating division/remainder, or other
  instruction whose ordering may expose a trap or side effect outside the
  memory model;
- body-produced SSA values do not escape the nest, except through a proven
  closed reduction or last-value carrier.

The CFG does **not** need to be cloned. A perfect canonical nest already has the
same block topology after interchange. The pass keeps the blocks and body in
place, creates new induction phis/tests/increments, and swaps which source
counter occupies the outer and inner loop-control positions. The pass consumes
the pipeline-owned natural-loop forest and preserves CFG analyses, invalidating
SSA-dependent facts after a successful swap.

### Memory legality

The pass forms an affine byte address for each body load/store across all
recognized enclosing and nested counters:

`root + sum(stride[k] * iteration[k]) + constant`

Every intermediate integer expression must stay within its signed IR type for
the whole rectangle; a potentially wrapping expression declines.

O0171 disambiguates distinct underlying objects; read/read pairs impose no
ordering. For a common root, normalize each address to zero-based iteration
ordinals, including the initial counters in the constant term. An overlapping
byte range with at least one write imposes an order. The only direction
reversed by a two-loop interchange is `(<, >)` (or its reverse before
normalizing source/sink order). Same-iteration statement order is unchanged.

O0172 computes conservative direction facts at any recognized nest rank: for
any direction vector (including unspecified components) it bounds the possible difference of affine byte addresses,
including both access widths. Equal-stride pairs use a bounded exact integer
test, falling back to conservative interval reasoning when the work budget is
exhausted. Unequal strides use direction-constrained interval bounds. A
possible reversed dependence blocks interchange; unknown roots also block it.
The test includes self-pairs, so partial overlap is not ignored. For an
adjacent swap, earlier components must be equal, the swapped components
must be opposite nonzero directions, and later components are unrestricted.
Each successful adjacent swap changes only the two control positions; repeated
passes can move the cheapest dimension inward through a deeper nest.

### Requirements and observable behavior

- **Must:** preserve byte-level memory ordering for every potentially
  conflicting access pair; decline unknown or reversing directions.
- **Must:** retain the existing non-wrapping counter and address proofs,
  post-loop counter semantics and strict profitability gate.
- **Should:** accept same-root elementwise operations and loop-carried
  dependences whose direction remains forward after permutation.
- **Could:** refine conservative unequal-stride answers and support additional
  imperfect-nest shapes.
- **Won't:** reorder an unproved side effect or invent independence from
  incomplete facts.

Given a profitable rectangular nest with same-cell loads and stores, when
interchange runs, then it swaps the counters and the verifier accepts the IR.
Given a dependence carried in opposite directions by the two counters, then
the pass must leave the nest unchanged, including when only part of a word
overlaps. Given a dependence carried by only one counter, then the order is
preserved by swapping the dimensions.
Given a perfect nest with an acyclic multi-block body, then the pass keeps
its CFG and rewires only the loop controls; an unmodeled loop-header phi or
an early exit blocks the transformation.

### Profitability

Profitability follows the **actual IR address coefficients**, not a hard-coded
array-layout assumption. For every memory access the pass compares the absolute
byte displacement produced by advancing the current inner counter with the
one produced by advancing the current outer counter. Interchange happens only
when the summed proposed inner displacement is strictly smaller.

Targetless callers retain the byte-displacement comparison. When a target
cost model is available, O0174 prices each access using representative cache
line widths and the explicitly available packed vector width. A stride at or
beyond a line consumes a line per access in this locality estimate; adjacent
elements gain a vector-lane discount only when a packed width is supplied.
This is a heuristic, not a cache simulator or a promise to vectorize. Both
orders are compared with the same model, and ties decline, so the next
fixpoint iteration cannot swap back.

Given equally costly cache-line-strided accesses, a cached target declines
an interchange even when one raw byte stride is smaller. Given the same
addresses without a target model, the previous strict stride comparison
still applies.

### Post-loop counters

PowerBASIC leaves `FOR` counters live after `NEXT`. The pass preserves that
observable state:

- uses of the old outer counter outside the nest become its proven final
  constant;
- the common mem2reg carrier phi that exposes the final inner counter after the
  outer loop is recognized, replaced by the inner counter's proven final
  constant, and removed.

A closed integer reduction may also survive interchange. The outer accumulator
phi must feed the inner accumulator phi; the latter must be updated once per
iteration by integer ADD, MUL, AND, OR or XOR with an independent term, and
its exit value must feed the outer accumulator. Neither intermediate
accumulator nor the update may have any other users inside the nest. Only the
outer accumulator may escape. The operation must have wrapping integer
semantics, for which these operations are associative and commutative.

The accumulator phis stay in their control positions when the counters swap:
they still fold exactly the same set of terms. Floating-point reductions,
subtraction, observable intermediate values, and other carried SSA state
decline. A last-value carrier with the same outer/inner phi topology may instead
replace its inner accumulator unconditionally on each iteration. If no
intermediate value has a user, the final tuple of a nonempty rectangle is
identical in both loop orders, so the final value is preserved. Control tests
and increments themselves must have no users other than their own branch or
counter phi.

Given a closed integer sum alongside a profitable memory walk,
interchange preserves the reduction's final SSA result and rewires its term
to the swapped counter; given an order-sensitive recurrence it declines.

## Array layout contract

Both lowering paths now use PowerBASIC's documented **first-subscript-fastest**
physical layout. Static and dynamic multidimensional addresses therefore agree
with the language ABI rather than merely agreeing with each other. The semantic
fix is regression-tested through `VARPTR` byte deltas, two-dimensional
`REDIM PRESERVE`, and the genuine-PBC differential array battery (`DIFF56`).

O0122 still deliberately reads the byte strides present in IR instead of
hard-coding a source-language dimension order. That keeps the transformation
usable for pointer/record access patterns and for future targets whose IR may
contain storage not originating from a BASIC array.

## Still planned

- Refine unequal-stride direction bounds and extend imperfect nests beyond
  invariant preheader work.
- Preserve general LCSSA values and other proven reductions beyond the closed
  wrapping integer pattern.
- Refine the cache and vector locality estimates with measured costs.

## References / design basis

Wolf and Lam, [A loop transformation theory and an algorithm to maximize parallelism](https://suif.stanford.edu/papers/wolf91b.pdf), establish the lexicographic dependence criterion. No external implementation code is reused.

LLVM's LoopInterchange implementation uses the standard rule for a perfect
nest: after permuting dependence-vector columns, no row may have `>` as its
leftmost non-`=` direction. It also separates legality from profitability and
conservatively rejects loop structures it does not understand. This
implementation uses those rules as a behavioral/design reference only; it is
independently structured for PB-Compiler's IR and no LLVM implementation code
or comments are copied.

The common `LOOPINT.BAS` fixture is compared against each staged vintage oracle
with both explicit optimizer modes; the self-differential test also enumerates
all advertised dialects, including those without a staged oracle.
