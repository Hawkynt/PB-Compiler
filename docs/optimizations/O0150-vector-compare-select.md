# O0150 — Vector compare, select, min/max and absolute value

| | |
|---|---|
| **Status** | ✅ Implemented for contiguous 16-bit lanes (full oracle verification pending) |
| **Stage** | IR / emitter |
| **Source** | [PackedLoopVectorization](../../PowerBasic.Compiler/Ir/Passes/PackedLoopVectorization.cs), [runtime](../../PowerBasic.Compiler/Runtime/DosRuntime.Packed.cs) |
| **Tests** | [AutoVectorizeTests](../../PowerBasic.Compiler.Tests/CodeGen/AutoVectorizeTests.cs), [BackendDialectDifferentialTests](../../PowerBasic.Compiler.Tests/Backend/BackendDialectDifferentialTests.cs), [VECWORD.BAS](../../tests/diff/VECWORD.BAS) and dialect batteries |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0108](O0108-branchless-select.md), [O0119](O0119-reduction-recognition.md) |
| **Split into** | [O0256](O0256-vector-blend-select.md), [O0257](O0257-vector-minmax.md), [O0258](O0258-vector-abs.md) |

## The idea

A per-element conditional becomes a mask rather than a branch. Recognizing
min/max and absolute value also allows specialized packed operations.

| Scalar shape | Vector form |
|---|---|
| `c(i) = (a(i) > b(i))` | `PCMPGTW` |
| `IF a(i) > b(i) THEN c(i) = a(i) ELSE c(i) = b(i)` | `PMAXSW` or mask blend |
| `IF a(i) = b(i) THEN c(i) = d(i) ELSE c(i) = e(i)` | `PCMPEQW`, `PAND`, `PANDN`, `POR` |
| `IF a(i) > 0 THEN c(i) = b(i) ELSE c(i) = 0` | signed comparison mask and `PAND` |
| `IF a(i) < 0 THEN a(i) = -a(i)` | sign mask, XOR, subtract |
| `IF a(i) = k THEN n = n + 1` | `PCMPEQW`, packed word accumulation and horizontal sum |

## Applies to

```basic
$CPU 80586 MMX
$OPTIMIZE SPEED
DIM i%, a%(0 TO 999), b%(0 TO 999), c%(0 TO 999)
FOR i% = 0 TO 999
  IF a%(i%) > b%(i%) THEN c%(i%) = a%(i%) ELSE c%(i%) = b%(i%)
NEXT
```

The existing native vectorizer recognizes the SSA store/select or a restricted
conditional control-flow shape. It proves contiguous addresses, allocated array
bounds and independent lanes before replacing the loop with a DOS runtime call.

## Acceptance contract

- **Must:** preserve true = -1, false = 0, signed and unsigned 16-bit comparisons,
  wraparound (including ABS(-32768)), scalar tails, and the final loop counter.
- **Must:** only replace loops with proven independent lanes and no observable
  side effects other than the destination store or wrapping count accumulation.
  Exact in-place aliasing is safe; shifted overlapping ranges are not.
- **Must:** keep checked or potentially trapping control flow scalar.
- **Should:** reuse the existing packed ABI and target feature policy.
- **Could:** use dedicated min/max and absolute instructions where available.
- **Won't:** speculate trapping expressions or widen the language's arithmetic.

## Implementation

- All six integer comparison predicates, with signed/unsigned ordering; unsigned
  ordering uses a sign-bit bias before signed comparison.
- Two-array min/max and independent array-arm blends, zero-arm selections and
  signed wrapping absolute value, including conditional in-place negation.
- Equality count against a constant word, with a wrapping word accumulator and
  the original initial count. Lossless promotion of a word to IEEE floating point
  for comparison against an exact, representable integer constant also qualifies
  (for example PowerBASIC's lowering of a negative literal). Fractional,
  non-finite and out-of-range keys are not rounded or truncated into word keys.
  Horizontal accumulation avoids requiring POPCNT.
- MMX/SSE2 masks and scalar remainders; supported direct operations also use
  AVX2/AVX-512. Operations needing a word mask rather than AVX-512's mask registers
  use a narrower supported encoding.
- No new dependencies. Other lane widths, arbitrary trapping expressions and
  min/max reductions are outside this word-lane implementation; see O0257.

### Given / When / Then

Given observable word arrays with negative, zero, equal and unequal elements and
a non-vector-sized trip count, when compiled for MMX with SPEED, then the packed
loop must emit SIMD and produce the same output as the OFF build, including the
tail. Given an unsupported target, potentially trapping arm or shifted overlap,
then the original scalar loop remains valid. Given an equality count with a
nonzero initial count, then packed accumulation must preserve that initial count.

The NUnit tests compare optimized and unoptimized execution; the portable dialect
test and VECWORD.BAS fixtures provide differential coverage. Full original-compiler
oracle execution and wider SIMD runtime verification remain pending.

### Reference material

- [Intel instruction reference](https://intel.github.io/SDM/sdm.html):
  PCMPEQW and PCMPGTW produce all-ones or all-zero word masks; PCMPGTW is signed.
- [LLVM vectorizer documentation](https://llvm.org/docs/Vectorizers.html):
  if-conversion and scalar epilogues describe the general transformation.

The implementation is repository-native; no external implementation code or
dependencies are required.
