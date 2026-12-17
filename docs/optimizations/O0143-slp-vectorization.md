# O0143 — Superword-level parallelism (SLP)

| | |
|---|---|
| **Status** | ✅ Implemented (full-width 16-bit binary packs, native SPEED) |
| **Stage** | Mid-end (late native pipeline) |
| **Source** | `Ir/Passes/PackedSlpVectorization.cs`, `Ir/Passes/IrMiddleEndPipeline.cs`, `Ir/Passes/PackedLoopVectorization.cs` |
| **Tests** | `PackedSlpVectorizationTests`, `AutoVectorizeTests` (IR legality, source shape, MMX differential execution) |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0074](O0074-wider-vectorization.md), [O0007](O0007-loop-unrolling.md) |

## The idea

[O0026](O0026-auto-vectorization.md) vectorizes **loops**. SLP vectorizes
**straight-line code**: isomorphic independent scalar statements in one basic
block are packed into a vector operation, whether or not they came from a loop.

Unrolling first and running SLP afterwards ("unroll-then-SLP") is the standard
way to catch loops the loop vectorizer rejects — the unroller produces the
adjacent isomorphic statements that SLP then packs.

## Applies to

```basic
TYPE Vec4
  x AS INTEGER
  y AS INTEGER
  z AS INTEGER
  w AS INTEGER
END TYPE
DIM a AS Vec4, b AS Vec4, c AS Vec4
c.x = a.x + b.x
c.y = a.y + b.y
c.z = a.z + b.z
c.w = a.w + b.w
```

## Native code

Each scalar statement has two loads, one arithmetic operation and one store. A full pack needs two packed reads, one packed operation and one packed store. The late native pass calls the existing packed runtime, which chooses MMX/SSE2/AVX2/AVX-512 according to the target. The following is the MMX kernel's equivalent inner operation sequence; address setup and the kernel loop are omitted.

```asm
    movq    mm0, [a]         ; four 16-bit lanes
    paddw   mm0, [b]
    movq    [c], mm0
    emms
```

## Requirements (MoSCoW)

- **Must:** after ordinary optimization and unrolling, recognize a full target-width pack of consecutive 16-bit stores of the same `+`, `-`, `AND`, `OR`, `XOR` or `*` operation on two consecutive load streams within one basic block. Reuse O0026's native packed kernels. The gate is optimization enabled, SPEED and a declared SIMD width.
- **Must:** prove constant byte offsets and in-bounds ordinary near storage using IR object identity, including byte-backed record fields. The destination must be disjoint from each input range or exactly coincide with it; reject shifted overlaps, unknown roots, device accesses, extra memory effects, external uses of lane values, and error-check/control-flow boundaries.
- **Must:** retain scalar code for incomplete packs, different operations, strides or unknown addresses. Every lane wraps independently as in O0026. Preserve operand order for subtraction.
- **Should:** accept commutative operand reversal when it restores contiguous streams without shuffles; allow unrolled statements and explicit source statements alike.
- **Could:** pack larger expression trees or interleave/shuffle lanes with a target cost model in a later extension.
- **Won't:** introduce new vector IR types, new dependencies or change hosted targets. Use a full-width, shuffle-free pack as the conservative SPEED profitability threshold, not a measured cycle guarantee.

## Observable behavior

- Given adjacent independent word expressions, when a full SIMD-width pack is available, then a single packed kernel replaces the scalar stores and the result bytes match scalar evaluation.
- Given exact in-place input, when lanes are otherwise independent, then the pack preserves each lane's original result.
- Given shifted overlap, external observation, checked arithmetic, non-adjacent fields or fewer than one vector, then the scalar statements remain.
- Given unrolled statements, when simplification exposes the same straight-line shape, then the same recognition applies without needing a loop.
- Given optimization off, a non-SPEED objective or no SIMD feature, then no SLP kernel is introduced.

## References

- Larsen and Amarasinghe, *Exploiting Superword Level Parallelism with Multimedia Instruction Sets* (PLDI 2000), https://doi.org/10.1145/358438.349320.
- [LLVM vectorizer documentation](https://llvm.org/docs/Vectorizers.html#the-slp-vectorizer): independent scalar operations and store-rooted packing.
- O0026 supplies the existing implementation of the arithmetic and target-specific encoding; the recognizer is repository-specific, independently implemented from the algorithmic description. No external code is reused.
