# O0130 — Runtime trip-count versioning

| | |
|---|---|
| **Status** | 🟡 Partial — implementation and validation tracked in #372 |
| **Stage** | IR middle end |
| **Verified by** | `LoopUnrollTests`, `AutoVectorizeTests`, `OptimizeAllDialectsTests` |
| **Source** | `Ir/Passes/LoopUnroll.cs`, `Ir/Passes/PackedLoopVectorization.cs`, `Runtime/DosRuntime.Packed.cs` |
| **Related** | [O0063](O0063-duff-unrolling.md), [O0129](O0129-unroll-factor-cost-model.md), [O0026](O0026-auto-vectorization.md), [O0146](O0146-vector-tail.md) |

## Contract

Under `$OPTIMIZE SPEED` only, a canonical integer unit-stride FOR whose start
or bound is not compile-time constant may have multiple versions. Preserve
the original entry comparison (including signedness), iteration order,
side effects, zero-trip behaviour and every live-out value, especially the
increment-then-test final counter.

- **Must:** choose the scalar loop for fewer than four iterations and the
  existing factor-four remainder-prologue loop for longer counts when
  profitable within the instruction budget. Compare the unsigned distance
  after the entry comparison succeeds, rather than a potentially wrapped
  signed trip count.
- **Must:** on native SIMD targets, permit an eligible elementwise 16-bit
  array loop to select the packed kernel at a count of at least the existing
  vectorization minimum and one full vector. Prove the address ranges and
  absence of loop-carried memory dependence before taking this path; the
  scalar kernel tail must cover every remaining element without over-reading.
  Unproven ranges, counter wrap, checked operations and unsupported layouts
  must not enter the packed path.
- **Must:** keep SSA valid and control-flow cycles single-entry; bound growth
  including the fallback copy, and leave unsupported shapes alone.
- **Should:** reuse the target SIMD width and existing unrolling and packed
  kernel policies, not duplicate the runtime arithmetic.
- **Could:** refine crossovers using measured target/body costs (O0174).
- **Won't:** introduce masked tails, new vector operations or non-unit-step
  trip proofs in this optimization.

## Observable behaviour

Given a variable bound, when optimized for speed, then the entry guard skips
empty loops, short loops retain the scalar test, and longer loops use grouped
iterations. For a legal packed loop, counts below the SIMD crossover use the
scalar/unrolled versions, while larger safe counts use the packed kernel
including its runtime tail. Given a disabled optimizer or a size/balanced
objective, no runtime versions are emitted.

For every path, output must match the unoptimized program byte for byte,
including the final counter and any loop-carried accumulator. Exercise zero,
one, both sides of each crossover, every remainder, descending loops,
signed-boundary distances and unsafe vector candidates. Verify the rewritten
SSA, and compare optimized and unoptimized execution across dialects.

## Example

```basic
$CPU 80586 MMX
$OPTIMIZE SPEED
DIM i%, n%, a%(0 TO 999), b%(0 TO 999), c%(0 TO 999)
FOR i% = 0 TO n%
  c%(i%) = a%(i%) + b%(i%)
NEXT
```

The version selector is based on the captured start and bound, never a
re-evaluation of source expressions. The native packed kernel already accepts
a count in CX and computes whole vectors followed by a scalar remainder.

Reference: [LLVM vectorizer documentation](https://llvm.org/docs/Vectorizers.html#epilogue-vectorization)
describes the minimum-count guard and scalar remainder strategy. This is a
design reference (LLVM is Apache-2.0 with LLVM exceptions); implementation
uses the existing repository's IR and kernels, not LLVM source code.
