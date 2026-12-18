# O0146 — Vector tail strategies

| | |
|---|---|
| **Status** | ✅ Implemented (guarded runtime scalar tail; masked/overlapping tails tracked separately) |
| **Stage** | Native IR + emitter |
| **Source** | `Ir/Passes/PackedLoopVectorization.cs` — `PlanRuntime`, `RewriteRuntime`; `Runtime/DosRuntime.Packed.cs` — `EmitPackedKernel` |
| **Tests** | `PowerBasic.Compiler.Tests/Ir/VectorTailTests.cs`, `PowerBasic.Compiler.Tests/CodeGen/AutoVectorizeTests.cs` |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0130](O0130-trip-count-versioning.md), [O0139](O0139-alignment-versioning.md) |
| **Split into** | [O0254](O0254-masked-vector-tail.md), [O0255](O0255-overlapping-vector-tail.md) |

## The idea

A vector loop processes `lanes` elements at a time; the last `n MOD lanes`
elements need separate treatment. Three strategies, in increasing order of
sophistication:

1. **Scalar tail** — the packed runtime executes the remainder one word at a
   time, whether the count is constant or calculated at runtime.
2. **Masked operations** — load and store with a lane mask, so the tail runs in
   the vector unit with the out-of-range lanes suppressed. Needs AVX-512-style
   masking (or a manual mask plus blend on SSE).
3. **Overlapping final vector** — process the last full vector's worth of
   elements *including some already-processed ones*, with identical duplicate
   stores permitted only when they are unobservable. One extra vector iteration replaces the whole tail.

Strategy 3 is only safe where re-processing is idempotent and the overlap does
not re-read data a store has changed.

## Applies to

```basic
$CPU 80586 MMX
$OPTIMIZE SPEED
DIM i%, n%, a%(0 TO 999), b%(0 TO 999), c%(0 TO 999)
FOR i% = 0 TO n%            ' n% unknown: no constant remainder
  c%(i%) = a%(i%) + b%(i%)
NEXT
```

## Runtime scalar tail contract

- **Must:** For a signed 16-bit ascending unit-step loop matching O0026, with a
  constant initial counter and an invariant runtime limit, select the existing
  packed kernel when the exact trip count fits its signed word argument,
  reaches its minimum profitable count and all three accesses stay within
  their distinct or exactly coincident near storage ranges.
- **Must:** Guard the limit before forming the count. For an inclusive
  comparison the exit counter is limit + 1; for an exclusive comparison it
  is limit. Preserve that counter even if it is read after NEXT.
- **Must:** A guard failure (including zero trips, short trips, possible
  counter wrap or out-of-range addresses) executes the unchanged scalar loop.
  No speculative reads or writes are allowed.
- **Must:** The kernel runs floor(count / lanes) whole vectors and
  count MOD lanes scalar words, in order, without touching inactive elements.
- **Should:** Reuse the existing kernel at every supported packed width.
- **Could:** Broaden the eligible loop shapes when dependence and trip-count
  analysis can prove them.
- **Won't:** Implement masked or overlapping tails here; these are tracked
  separately by O0254 and O0255.

For the bounded fixed-object loops accepted by [O0130](O0130-trip-count-versioning.md), the packed kernel computes whole vectors and executes the dynamic scalar remainder. Other layouts stay scalar.

### Observable behaviour (Given / When / Then)

- Given an opaque runtime limit, when SPEED and SIMD are enabled and the
  range is safe, then the packed call is emitted and the output agrees with
  the scalar oracle for zero, short, exact and non-exact vector counts.
- Given an in-place operation at the same index, when a partial vector
  remains, then each element is updated exactly once and the untouched
  suffix and final counter remain identical.
- Given a possible loop-carried dependence or an unproved address, when
  vectorization is attempted, then the original loop remains.

Reference: [LLVM Loop Vectorizer](https://llvm.org/docs/Vectorizers.html)
describes runtime trip counts and scalar epilogues. The implementation uses
the existing PB kernels; no upstream implementation code is reused.

## Implementation

The existing native pass recognizes a constant start, unit increment and an
invariant limit. For dynamic limits it proves the byte offsets are affine,
with stride two and no loss of information in casts or intermediate wrap. It bounds the count
by all three static storage sizes and rejects shifted in-place accesses.
The signed limit guard selects the packed call or the original scalar loop.
The packed path rejoins the original header with the final counter, preserving
its SSA uses without a separate exit-counter rewrite. The existing packed
kernel divides the runtime count into whole vectors and scalar words.

The native SIMD pipeline reserves matching loops before scalar runtime
unrolling (`LoopUnroll`); unsupported operations retain the normal unrolling
path.

Loops with runtime steps, checked arithmetic or bounds checks in the body,
unknown storage sizes, or non-affine addresses remain scalar. The native
MMX execution tests compare against `$OPTIMIZE OFF`; the IR tests cover all
four widths. Masked and overlapping strategies remain separate issues.
