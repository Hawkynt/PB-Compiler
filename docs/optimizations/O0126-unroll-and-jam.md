# O0126 — Unroll and jam

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/LoopUnrollAndJam.cs` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/LoopUnrollAndJamTests.cs`, `IrPassObservableEquivalenceTests.cs`, `tests/diff/O0126.BAS` |
| **Related** | [O0007](O0007-loop-unrolling.md), [O0120](O0120-multiple-accumulators.md), [O0127](O0127-loop-interleaving.md) |

## Specification

Unroll the outer counted loop by two, then fuse the two inner iterations.
For example, a rectangular array kernel can load `b%(j%)` once and use it
for both `a%(i%, j%)` and `a%(i% + 1, j%)`. Unlike ordinary unrolling,
the inner loop runs once per pair of outer iterations.

### Must

- Match a perfect two-level constant-trip counted nest, with a single straight-line
  inner body, integer counters and no counter wrap.
- Prove that the new iteration order preserves memory dependences, using the
  same conservative affine/alias proof as O0122. Reject unknown or overlapping
  write dependences, calls, trapping operations, and loop-carried body values.
- Reuse an outer-independent load across the two lanes; preserve both lanes'
  distinct addresses and values.
- Keep an odd final outer iteration as a scalar inner loop. Preserve both
  counters' original post-loop values and valid SSA/CFG.
- Leave zero/single-trip, unsupported or unprofitable nests unchanged.
- Preserve observable output in both optimizer modes and every supported dialect.

### Should

Use a bounded factor-two body growth budget and require at least one reusable
load. Run before ordinary unrolling can destroy the perfect nest.

### Could

Use the general register-pressure and unroll-factor cost model when it can
evaluate nested loops.

### Won't

This pass does not speculate on unknown dependences, reassociate floating-point
reductions, or change the execution order of calls. A shared accumulator in the
original illustrative example is not legal without a separate reduction proof.

## Observable behavior

- Given independent rows and a common inner-indexed source, when optimized,
  then one inner body contains two stores fed by one shared load.
- Given an odd outer count, when optimized, then the final row executes once
  in an unjammed remainder and the exit counters retain their original values.
- Given a descending progression, when optimized, then the second lane uses
  the original negative step.
- Given a possible cross-iteration dependence, a single outer iteration, or
  no reusable load, when optimized, then the nest remains unchanged.

## Reference

[LLVM pass documentation — loop-unroll-and-jam](https://llvm.org/docs/Passes.html#loop-unroll-and-jam)
and [transformation metadata](https://llvm.org/docs/TransformMetadata.html#unroll-and-jam).
The transformation is independently implemented using existing repository IR
and legality analysis; no external implementation code is imported.
