# O0255 — Overlapping final vector

| | |
|---|---|
| **Status** | ✅ Implemented (constant-trip packed INTEGER loops; verification pending CI) |
| **Stage** | IR + native runtime emitter |
| **Source** | `Ir/Passes/PackedLoopVectorization.cs` — `CanOverlapTail`; `Runtime/DosRuntime.Packed.cs` — `EmitPackedKernel`, `EmitPackedVector`; `Backend/RuntimeAbi.cs` |
| **Tests** | `O0255OverlappingVectorTailTests` — kernel selection, scalar equivalence, sentinels, alias/check fallbacks |
| **Related** | [O0146](O0146-vector-tail.md), [O0252](O0252-safe-overread-versioning.md) |
| **Split from** | [O0146](O0146-vector-tail.md) |

## The idea

Process the last full vector's worth of elements *including some already
processed ones*, so one extra vector iteration replaces the entire tail. The
overlap re-computes a few elements rather than running a scalar loop.

## Applies to

```basic
' 10 elements, 4 lanes: vectors at 0-3, 4-7, and 6-9 (overlapping 6-7)
FOR i% = 0 TO 9
  c%(i%) = a%(i%) + b%(i%)
NEXT
```

## What it needs

- **Idempotence** for the overlapped elements: `c(i) = a(i) + b(i)` recomputes
  the same value, but `c(i) = c(i) + 1` does not — so the transform is legal only
  for bodies whose output does not depend on its own previous output.
- The array must be long enough for one full vector; shorter loops keep the
  scalar path.
- No `$ERROR` checking, since an element would be checked twice.

## Requirements (MoSCoW)

- **Must:** for an eligible constant-trip packed INTEGER loop with `n >= lanes` and
  `n MOD lanes != 0`, process the ordinary full vectors and then the vector
  starting at `n - lanes`. Never access bytes outside the original element range.
- **Must:** prove that the complete destination range is disjoint from both input
  ranges in ordinary allocated storage; the input ranges may coincide. Repeated
  stores of the same value are then unobservable. In-place, unknown, checked
  (with surviving element checks), and non-idempotent loops retain their existing
  path; exact multiples need no extra vector.
- **Must:** preserve the existing SIMD width, optimizer/CPU gates, FOR exit
  value, and MMX state cleanup. A target without SIMD retains its scalar path.
- **Should:** use unaligned-safe loads for the overlapping vector, and reuse
  the packed instruction emission rather than introduce new arithmetic.
- **Could:** extend the proof to runtime trip counts and runtime alias checks
  when O0146/O0152 support them.
- **Won't:** introduce masked stores, speculative overreads, or new vectorizable
  loop shapes here.

## Observable behaviour (Given / When / Then)

- Given disjoint arrays and a nonzero remainder, when SPEED vectorization is
  enabled, then the overlapping kernel is selected and the entire destination
  and final counter agree with the unoptimized program.
- Given an exact multiple, a trip shorter than one vector, checked arithmetic,
  or an input that is also the destination, when compiled, then the overlapping
  kernel is not selected and the observable output remains unchanged.
- Given MMX, SSE2, AVX2 or AVX-512, when the overlapping kernel is emitted, then
  its final vector stays within the original range and uses the selected width.

The algorithm is derived from the range arithmetic above, independently of
external implementation code. See also the
[Highway SIMD tutorial](https://google.github.io/highway/en/master/tutorial.html)
on reprocessing a final full vector for idempotent operations.

## Implementation

The IR selects a separate `_overlap` kernel only for in-bounds, non-aliasing
ranges and a nonzero constant remainder. The runtime rewinds all three pointers
by `width - 2 * remainder` after the ordinary vector loop, emits one final
packed operation, then releases MMX state if needed. SSE2 uses explicit
unaligned loads for both operands. The existing scalar-tail kernels (including
checked preflight) are unchanged; the overlap family occupies its own runtime
section so trimming can omit it independently. Variable-trip loops remain out
of scope.

Only the six lane-local arithmetic kernels have an overlap twin. On AVX-512BW
the [O0254](O0254-masked-vector-tail.md) masked tail is used instead, since it
writes no element twice. After [O0139](O0139-alignment-versioning.md) alignment
peeling, the final vector always uses unaligned accesses.
