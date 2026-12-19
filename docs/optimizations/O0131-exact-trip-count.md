# O0131 — Exact trip-count computation

| | |
|---|---|
| **Status** | ✅ Implemented for integer recurrences — execution verified on the in-repo 8086 emulator only, not DOSBox or a genuine compiler |
| **Stage** | Mid-end analysis |
| **Source** | [IrTripCount.cs](../../PowerBasic.Compiler/Ir/Analysis/IrTripCount.cs), [IrScalarEvolution.cs](../../PowerBasic.Compiler/Ir/Analysis/IrScalarEvolution.cs) |
| **Verified by** | [IrTripCountTests.cs](../../PowerBasic.Compiler.Tests/Ir/IrTripCountTests.cs), [IrScalarEvolutionTests.cs](../../PowerBasic.Compiler.Tests/Ir/IrScalarEvolutionTests.cs), [LoopUnrollTests.cs](../../PowerBasic.Compiler.Tests/Ir/LoopUnrollTests.cs), [BackendDialectDifferentialTests.cs](../../PowerBasic.Compiler.Tests/Backend/BackendDialectDifferentialTests.cs) |
| **Related** | [O0007](O0007-loop-unrolling.md), [O0112](O0112-countdown-loop.md), [O0129](O0129-unroll-factor-cost-model.md), [O0016](O0016-value-fact-analysis.md) |

## Contract

A canonical additive integer recurrence is tested before each body entry; the
increment occurs before the next test. The count is the least nonnegative
index at which the continuation predicate fails. This models PB's FOR/NEXT
wrap behavior (QUIRKS 2.28–2.29) after lowering, not mathematical integers.
A header count is conditional on reaching the latch; consumers requiring
the actual body count must exclude other exits.

- **Must:** one pure query for integer constants of widths 8, 16, 32 and 64,
  signed/unsigned relational predicates and equality/inequality. Return zero
  for a failed initial test, unknown for a nonterminating recurrence or a
  result that cannot fit a signed 64-bit count. Zero step is stationary.
- **Must:** derive counts without walking every iteration. Normalize bit
  patterns and rotate signed order into unsigned order. For modulus M,
  initial coordinate x and step d, the coordinate at index k is
  (x + k*d) mod M. Find the first index in the complement of the continuation
  interval. Its period is M/gcd(M,d). For a prefix of n entries the number
  in an inclusive interval [l,h] is F(n,M,d,x+M-l) - F(n,M,d,x+M-h-1),
  where F(n,m,a,b) is sum of floor((a*k+b)/m) for 0 <= k < n.
  Floor sums reduce by Euclidean division and prefix hit counts are monotonic,
  allowing binary search. Widen all arithmetic before subtraction or division.
- **Must:** reuse the scalar-evolution recurrence and O0016 intervals.
  Return a symbolic expression for an invariant start/bound/step when the
  8/16/32-bit interval proves a nonzero, correctly directed step and the final increment
  cannot wrap. For ascending inclusive bounds the expression is
  max(0, floor((bound-start)/step)+1); reverse distance and step for descending.
  Strict bounds use ceiling instead. Unknown is not zero.
- **Must:** unrolling, packed vectorization and counted-loop consumers share the constant query;
  their existing legality, budget, and early-exit guards remain independent.
- **Should:** preserve the existing scalar-evolution constant query as a
  compatibility facade.
- **Could:** use the symbolic expression in subsequent profitability decisions.
- **Won't:** speculate on floating-point exactness, checked increments,
  noncanonical or multi-exit shapes, symbolic 64-bit bounds, or dynamic steps whose direction is not
  proven. No new runtime transformation is required.

## Observable behavior

Given a zero-trip, increasing, decreasing, wrapping or unsigned recurrence,
when its count is queried, then the answer matches a width-truncated
increment/test oracle. Given a cycle with no failing test, then the answer is
unknown. Given a long terminating progression, then the result does not depend
on a simulation budget. Given proven invariant ranges, then the symbolic
expression evaluates to the same count for each permitted input; otherwise
the query declines. The fast dialect test compares unnormalized emulator output
in both optimizer modes. Given a BASIC program compiled with either optimizer mode,
then its observable output remains identical to the existing dialect oracle.

## References

The PB dialect contract is documented in [QUIRKS](../QUIRKS.md).
[LLVM ScalarEvolution](https://llvm.org/doxygen/classllvm_1_1ScalarEvolution.html)
is a reference for the distinction between an exit count and a trip count.
The [floor-sum definition](https://atcoder.github.io/ac-library/master/document_en/math.html)
is a mathematical reference; the implementation is independently derived,
not a port of either library.
