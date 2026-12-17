# O0145 — Vector reduction

| | |
|---|---|
| **Status** | ✅ Implemented (wrapping near 16-bit sums; wider execution pending) |
| **Stage** | Native IR + DOS runtime |
| **Source** | `Ir/Passes/PackedLoopVectorization.Reduction.cs`, `Runtime/DosRuntime.PackedReduction.cs`, `Backend/RuntimeAbi.cs` |
| **Tests** | `Ir/VectorReductionTests.cs`, `CodeGen/VectorReductionTests.cs` |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0119](O0119-reduction-recognition.md), [O0120](O0120-multiple-accumulators.md) |

## The idea

A reduction loop (`s = s + a(i)`) vectorizes by keeping the accumulator
**packed**: each lane accumulates its own partial result, and a single
horizontal combine after the loop produces the scalar answer. With two or four
vector accumulators the vector-add latency is hidden as well.

This is the single most common loop shape in numeric BASIC code and the most
valuable extension of [O0026](O0026-auto-vectorization.md), which today handles
only elementwise `c(i) = a(i) OP b(i)`.

## Applies to

```basic
$CPU 80586 MMX
$OPTIMIZE SPEED
DIM i%, s%, a%(0 TO 999)
FOR i% = 0 TO 999
  s% = s% + a%(i%)
NEXT
```

## Scalar fallback

The scalar accumulate loop — already excellent
([O0005](O0005-register-residency.md) +
[O0030](O0030-induction-variable-strength-reduction.md) give
`ADD DI,[BX] / ADD BX,2 / ADD SI,1`), but one element per iteration.

## Packed implementation (MMX example)

```asm
    pxor    mm1, mm1              ; four partial sums
Top:
    paddw   mm1, [si]
    add     si, 8
    dec     cx
    jnz     Top
    ; horizontal combine: fold the four lanes into one
    movq    mm0, mm1
    psrlq   mm0, 32
    paddw   mm1, mm0
    movq    mm0, mm1
    psrlq   mm0, 16
    paddw   mm1, mm0
    movd    eax, mm1
    emms
```

## Legality and limits

- The existing `ParallelReduction` SSA recognizer supplies the identity (zero).
  The native pass additionally proves the two-block loop, contiguous in-object
  addressing and absence of other observable effects.
- The **legality argument**: splitting a sum across lanes is exact because
  16-bit addition is associative modulo 2¹⁶ — each lane's partial sum wraps
  exactly as the scalar accumulator would, and the horizontal combine wraps the
  same way. This does **not** hold for a float reduction.
- A scalar tail consumes the remaining words; a surviving error check keeps
  the original loop. The original seed is combined once in the caller.
- SSE2, AVX2 and AVX-512BW use the widest supported packed accumulator and one final stack
  spill for the horizontal combine. AVX-512F without BW uses AVX2; matching
  and runtime emission share the same packed integer width. Short loops may
  already have been unrolled.


## Acceptance specification

- **Must:** with native SPEED optimization and a declared packed integer width,
  replace a straight-line, constant-trip, unit-stride 16-bit integer sum of
  contiguous near array elements with a packed accumulator and a single final
  horizontal combine. The initial scalar value participates exactly once.
  Preserve the final FOR counter and every exit use.
- **Must:** use only whole vectors, then add remaining words in scalar order.
  No read past the final element; no reassociation of observable intermediate
  sums, floating-point operations or surviving bounds/overflow checks.
  Decline uncertain addressing, other side effects and nonterminating loops.
- **Should:** use the available MMX/SSE2/AVX2/AVX-512BW width, unaligned-safe
  loads, and release MMX state before returning.
- **Could:** split the vector accumulator into independent chains once a
  target cost model justifies it (O0120).
- **Won't:** generalize to other reduction operators or dynamic trip counts
  as part of this sum-specific pass.

### Given / When / Then

- Given a sufficiently long word sum with a nonzero seed, negative inputs
  and wraparound, when optimized for speed, then a packed sum is emitted and
  the final sum and FOR counter agree byte-for-byte with the scalar build
  and with a separately calculated mathematical result.
- Given exact-vector and remainder lengths, when lowered, then only complete
  vectors are read and all remaining elements contribute exactly once.
- Given a short loop, a non-unit address stride, an observed running total,
  or a loop carrying a surviving trap, when optimized, then it stays scalar.
- Given no SIMD feature or no SPEED optimization, when compiled, then the
  packed reduction kernel is not selected. A portable array reduction must
  produce identical stdout and exit code in both optimizer modes for every
  dialect, and agree with its fixed mathematical result.

References: [LLVM loop vectorizer reductions](https://llvm.org/docs/Vectorizers.html)
and [Intel packed integer addition](https://intel.github.io/SDM/instruction/PADDB-PADDW-PADDD-PADDQ.html).
Implementation is original and reuses the repository's IR and assembler;
no external source code or dependency is imported.
