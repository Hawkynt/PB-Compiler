# O0139 — Alignment peeling and access versioning

| | |
|---|---|
| **Status** | ✅ Implemented for the existing near packed 16-bit kernels |
| **Stage** | Emitter |
| **Source** | `Runtime/DosRuntime.Packed.cs` — `EmitPackedKernel`, `EmitSegmentGuard`, `EmitAlignmentPeel`, `EmitWholeVectors` |
| **Tests** | `CodeGen/AutoVectorizeTests.cs`, `Runtime/PackedAlignmentTests.cs` |
| **Related** | [O0115](O0115-loop-peeling.md), [O0137](O0137-load-widening.md), [O0026](O0026-auto-vectorization.md) |
| **Split into** | [O0251](O0251-misaligned-versioning.md), [O0252](O0252-safe-overread-versioning.md) |

## The idea

Wide and vector accesses want aligned, in-bounds memory. Three techniques make
that true rather than assumed:

1. **Alignment peeling** — run scalar iterations until the pointer reaches the
   required boundary, then enter the aligned main loop;
2. **Misaligned versioning** — emit an aligned fast path and an unaligned (or
   scalar) fallback, chosen by a runtime test on the pointer's low bits;
3. **Safe over-read versioning** — permit a widened load past the last element
   only when there is provably accessible padding behind the data; otherwise use
   a scalar tail.

The third is the one that turns "usually works" into "always correct": reading
four bytes where two remain is a bounds violation or, at a segment boundary, a
genuine fault.

## Applies to

```basic
$CPU 80586 MMX
$OPTIMIZE SPEED
DIM i%, n%, a%(0 TO 999), b%(0 TO 999), c%(0 TO 999)
FOR i% = 0 TO n%
  c%(i%) = a%(i%) + b%(i%)
NEXT
```

## Emitted strategy (MMX example)

```asm
    ; after the segment-span and compatible-residue guards,
    ; peel until the three near pointers are 8-byte aligned
PeelTop:
    test    bx, 0007h
    jz      Aligned
    ...                      ; check remaining count; one scalar element
    jmp     PeelTop
Aligned:
    ...                      ; the aligned vector kernel
    ...                      ; scalar tail for the remainder
```

## Scope

The emitter guards actual near addresses at runtime; already aligned pointers
skip the scalar head. The existing constant-trip recognition and error
preflight are unchanged. Static guard elimination using congruence facts and
read-only padded tail elimination are separate follow-ups (O0251 and O0252).
The current packed ABI deliberately carries no padding permission: the exact
scalar tail is mandatory even if the storage happens to have spare bytes.

## Implementation contract

- **Must:** preserve the packed 16-bit kernel ABI and scalar iteration order.
  Given three near pointers with equal even residues modulo the vector width,
  peel at most one vector minus one element, stopping before a full vector
  no longer fits. For MMX and SSE2 the paragraph-aligned DS base makes these
  offset facts sufficient for physical alignment; wider vectors add the low
  bits of the real-mode linear segment base (`DS << 4`) before testing.
- **Must:** when residues differ or are odd, use an unaligned kernel rather
  than peel indefinitely. For SSE2, the unaligned version loads both operands
  with MOVDQU and uses register-register arithmetic; the aligned version may
  use MOVDQA and an arithmetic memory operand. AVX2/AVX-512 likewise choose
  aligned or unaligned moves using the actual linear alignment test.
- **Must:** before widening, reject a span whose last byte crosses the near
  segment boundary; execute the original scalar kernel instead. A zero count
  accesses nothing. Only complete vectors are loaded or stored; a scalar
  remainder handles the rest. The packed ABI carries no object capacity, so
  neither padding nor permission to overwrite padding may be inferred.
- **Should:** share the scalar iteration emitter between the head and tail,
  and keep the existing checked-overflow preflight unchanged.
- **Could:** use explicit storage-capacity facts for read-only padded tails
  when available (O0252); this kernel does not have such facts.
- **Won't:** introduce new vectorization candidates, infer alignment from
  element type alone, or widen the final store into padding.

### Observable behavior

Given a vectorizable loop, when the starting addresses are aligned, equally
misaligned, or incompatible, then optimized output equals scalar output.
Given a short or non-multiple trip count, no vector access may extend beyond
the requested span. Given SSE2 code generation, both aligned and unaligned
instruction sequences are emitted, and the unaligned arithmetic is register
only. Given a target without packed support, the original scalar path remains.

References: [Intel vectorization guidelines](https://www.intel.com/content/www/us/en/docs/dpcpp-cpp-compiler/developer-guide-reference/2023-1/vectorization-programming-guidelines.html)
and [Intel full-vector padding guidance](https://www.intel.com/content/www/us/en/developer/articles/technical/utilizing-full-vectors.html).
Original implementation in the existing emitter; no external source code reused.
