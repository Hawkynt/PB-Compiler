# O0119 — General reduction recognition

| | |
|---|---|
| **Status** | ✅ Implemented (recognition; no reassociation) |
| **Stage** | Mid-end |
| **IR** | `Ir/Analysis/IrReductionAnalysis.cs`, `IrAnalyses.Reductions`; consumer: `Ir/Passes/ParallelReduction.cs` |
| **Verified by** | `IrReductionAnalysisTests`, `ParallelReductionTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0005](O0005-register-residency.md), [O0120](O0120-multiple-accumulators.md), [O0145](O0145-vector-reduction.md), [O0073](O0073-algorithmic-idiom-catalog.md) |

## The idea

A **reduction** is a loop-carried variable updated by an associative operation
with the loop's own values: sum, product, minimum, maximum, `AND`, `OR`, `XOR`,
count. Recognizing the pattern *as a reduction* — rather than as an arbitrary
loop-carried dependency — is what unlocks:

- prioritizing the reduction value for a register
  ([O0005](O0005-register-residency.md));
- splitting it into several accumulators
  ([O0120](O0120-multiple-accumulators.md));
- vectorizing it with a horizontal combine at the end
  ([O0145](O0145-vector-reduction.md));
- replacing it with a closed form when the inputs are affine
  ([O0020](O0020-idiom-replacement.md) already does this for the arithmetic
  series).

## Applies to

```basic
DIM i%, s%, m%, f%, a%(0 TO 999)
FOR i% = 0 TO 999
  s% = s% + a%(i%)                          ' sum
  IF a%(i%) > m% THEN m% = a%(i%)           ' maximum
  f% = f% XOR a%(i%)                        ' xor-fold / checksum
NEXT
```

## Specification

**Must:** expose a read-only SSA analysis of natural loops with a unique entry
and latch. For each integer header phi of width 1–64 bits, identify its initial value, update,
independent input, reduction kind and width-correct identity. Recognize addition
(including counts), multiplication, AND, OR and XOR with either operand order.
Recognize signed and unsigned minimum/maximum using a compare/select or a
conditional branch whose two incoming values merge at a phi. Strict and
inclusive comparisons are equivalent when the operands tie.

**Must:** reject floating-point folds, non-associative operations, inputs
transitively dependent on the accumulator, and recurrences with extra in-loop
uses of the running value or update (including loop-control uses).
Do not classify a recurrence whose update is outside the loop, or a conditional
merge with ambiguous control flow. Constant inputs are allowed for counts and
other repeated folds. Identity is zero for add/or/xor, one for multiply,
all bits set for AND, and the opposite extreme of the comparison domain for
min/max. The comparison predicate, not the storage type, determines signedness.

**Should:** reuse this classification in O0312 while retaining its existing
counted-loop and worker-privatization restrictions. Cache the analysis through
the function analysis manager, using the existing natural-loop forest.

**Could:** expose these descriptors to future register-allocation and vectorization
consumers. **Won't:** change execution order, remove overflow checks, or perform
parallelization, multiple-accumulator splitting or vectorization in O0119.
Those transformations require separate legality proofs (including memory and
error effects); a recognized recurrence is not such a proof.

## Acceptance behaviour

- Given an integer fold in SSA, when analyzed, then its kind, operands, seed
  and neutral element are reported without changing the IR.
- Given a conditional min/max with matching values and comparison, when
  analyzed, then the correct signed/unsigned kind and identity are reported
  regardless of operand or branch order.
- Given an observed running value, dependent input, ambiguous merge, or
  non-associative/float operation, when analyzed, then no reduction is reported.
- Given a counted loop eligible for O0312, when its existing consumer runs,
  then its supported binary descriptors retain their existing contract.
- Given any dialect and optimizer mode, observable output remains identical
  to the oracle; recognition alone makes no IR edits.

Reference: [LLVM loop vectorizer documentation](https://llvm.org/docs/Vectorizers.html#reductions)
describes the same associative integer operator families. The implementation is
derived from the repository's SSA and existing O0312 matcher, without external
source reuse.

## Implementation

`IrAnalyses.Reductions` caches descriptors keyed by header phi and natural loop.
The existing parallel-reduction consumer uses the descriptors for its binary
fold subset; its counted-loop and use restrictions remain in place. Conditional
extrema are reported as facts, not rewritten. Register residency and packed
vectorization retain their existing legality and profitability checks.
