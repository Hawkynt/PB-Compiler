# O0120 — Multiple accumulators break the dependency chain

| | |
|---|---|
| **Status** | ✅ Implemented (exact counted integer reductions; target-gated) |
| **Stage** | Mid-end |
| **Source** | [`MultipleAccumulators`](../../PowerBasic.Compiler/Ir/Passes/MultipleAccumulators.cs), `TargetCost`, `IrMiddleEndPipeline` |
| **Tests** | [`ParallelReductionTests`](../../PowerBasic.Compiler.Tests/Ir/ParallelReductionTests.cs) |
| **Related** | [O0119](O0119-reduction-recognition.md), [O0121](O0121-reduction-tree-balancing.md), [O0126](O0126-unroll-and-jam.md) |

## The idea

`sum = sum + a(i)` is a serial dependency: iteration *n+1*'s add cannot start
until iteration *n*'s finishes. Splitting the reduction into several independent
accumulators, combined once at the end, breaks the chain — each partial sum
progresses independently.

```basic
s0 = s0 + a(i)   : s1 = s1 + a(i+1)
s2 = s2 + a(i+2) : s3 = s3 + a(i+3)
' ... then s = s0 + s1 + s2 + s3
```

## Applies to

```basic
$OPTIMIZE SPEED
DIM i%, s%, a%(0 TO 999)
FOR i% = 0 TO 999
  s% = s% + a%(i%)
NEXT
```

## Today

On 8086–486 the original single accumulator remains. On Pentium-class native
SPEED targets the late middle end splits eligible scalar reductions after packed
vectorization and before address induction.

## Specification (target-gated)

Four independent scalar accumulators on a Pentium-class or newer native target
under SPEED; combine them once on the exit edge. The original seed belongs to
exactly one lane, with the other lanes initialized to the operator identity.

### Requirements (MoSCoW)

- **Must:** preserve exact modular integer add, multiply, AND, OR and XOR
  semantics; preserve the order of the original input computations and the
  final induction value. Reject observable running totals and checked or
  floating-point reductions. Never activate on 8086–486 or outside SPEED.
- **Must:** use the existing `ParallelReduction` and `CountedLoop` proofs;
  require an exact, single-entry, straight-line counted loop, with at least
  32 iterations divisible by four, one reduction and no other carried state
  besides the induction variable. Bound the duplicated body size.
- **Should:** preserve exit phi edges and SSA validity; do not repeatedly split
  a loop that already has multiple accumulators.
- **Could:** support remainder iterations, variable counts, and other loop
  shapes later. Unsupported shapes stay serial.
- **Won't:** introduce relaxed floating-point arithmetic, SIMD, threads, or
  an independent register allocator.

### Observable behavior

Given a supported integer reduction with a nonzero seed, when the eligible
native SPEED pass runs, then four independent loop-carried partial results
feed the original exit value, with exactly the same width-wrapped result and
final counter. Given an unsupported target, objective, count, or observable
running value, when optimization runs, then the original loop is unchanged.

Reference: [LLVM vectorizer documentation, partial unrolling](https://llvm.org/docs/Vectorizers.html#partial-unrolling-during-vectorization).
The implementation is original and uses the existing SSA utilities; no external
code or dependency is imported.
