# O0149 — Saturating narrowing and pack recognition

| | |
|---|---|
| **Status** | 🟡 Partial — native pack recognizer and kernels implemented; end-to-end verification pending |
| **Stage** | Native SSA loop optimization and DOS runtime |
| **Source** | `Ir/Passes/SaturatingPack.cs`, `Ir/Passes/PackedLoopVectorization.cs`, `Runtime/DosRuntime.Packed.cs` |
| **Tests** | `Ir/SaturatingPackRecognitionTests.cs`, `CodeGen/SaturatingPackTests.cs` |
| **Related** | [O0148](O0148-packed-width-selection.md), [O0150](O0150-vector-compare-select.md), [R0004](R0004-asm-intrinsics.md) |

## The idea

Clamping followed by narrowing is one instruction on the SIMD units:
`PACKUSWB` packs words to unsigned bytes with saturation, `PADDUSB`/`PSUBUSB`
add and subtract with saturation. The scalar source spells it as a compare and
two assignments — the classic graphics "clamp to 0..255" — which is exactly the
shape to recognize.

## Applies to

```basic
DIM i%, src%(0 TO 999), dst(0 TO 999) AS BYTE, v%
FOR i% = 0 TO 999
  v% = src%(i%) + 40
  IF v% > 255 THEN v% = 255
  IF v% < 0 THEN v% = 0
  dst(i%) = v%
NEXT
```

## Implementation

The native SPEED loop pass checks signed word clamp decisions against the
exact byte bounds. A single ordinary word load and byte store must address
distinct allocated arrays with contiguous, in-bounds indices. All intermediate
values must stay inside the loop except for the final counter. The runtime
receives the two addresses, wrapping word addend and trip count.

For MMX the kernel processes eight input words at once:

```asm
    movq     mm0, [bx]
    movq     mm1, [bx+8]
    paddw    mm0, mm2       ; wrapping addition, not saturating addition
    paddw    mm1, mm2
    packuswb mm0, mm1       ; eight consecutive unsigned bytes
    movq     [di], mm0
```

The signed destination uses PACKSSWB instead. SSE2 processes sixteen
words using XMM registers. Wider targets currently use the SSE2 kernel
because wider VPACK instructions interleave independent 128-bit lanes.
A scalar tail handles any remaining elements; MMX exits with EMMS.

A same-signedness BYTE or SBYTE source widened to INTEGER can instead
use one vector load, one packed saturating add/sub and one vector store.
For unsigned input the bias magnitude must fit in 0..255; for signed
input the add/sub operand must fit in -128..127. For example, signed
addition by 128 can use PSUBSB with -128. Both kernels use a scalar
tail with the same signedness and arithmetic. A word source still uses
wrapping PADDW followed by PACK; substituting saturation for its wrapping
add would change the result at the signed-word limits.

The recognizer falls back to the original loop when it cannot prove
the exact clamp, memory layout, representable byte bias or control flow.
PowerBASIC relational SELECT CASE arms spell `CASE > 255` and
`CASE < 0` (without IS).

## Acceptance specification

**Must:** recognize a counted near-array loop that clamps a signed 16-bit
value to the exact unsigned byte range (0..255) or signed byte range
(-128..127) before truncation. Preserve the signed word arithmetic before
the clamp, including wrapping addition; never replace it with saturating
arithmetic unless the two are proved equivalent. Recognize compare/select
and equivalent side-effect-free conditional control flow from IF, MIN/MAX
and SELECT CASE. A negative literal may make MIN%/MAX% compare through
SINGLE: allow only exact signed-word conversions and ordered comparisons
against integral signed-word constants; no general floating arithmetic,
rounding of fractions, NaNs or overflow. Preserve the final FOR counter, element order, and all
observable stores. Use a scalar remainder without reading or writing beyond
the original trip count.

**Should:** reuse the native packed loop runtime and assembler; choose a
supported pack width, with no MMX state live across the return. Reject
unprofitable loops and any uncertain address, alias, side effect, overflow
check, non-exact bounds or escaping intermediate. Without SPEED and a
supported SIMD target retain scalar behavior; do not emit unused saturation
kernels in a faithful unoptimized runtime.

**Must also:** recognize the same exact clamp after adding or subtracting a
constant from a same-signedness byte source widened to a word. Select
`PADDUSB`/`PSUBUSB` for unsigned lanes or `PADDSB`/`PSUBSB` for signed lanes
when the constant is representable in the instruction's byte operand and
word arithmetic cannot wrap. A clamp arm that cannot be reached may already
have been removed by the preceding range passes; prove equivalence over all
256 possible input bytes rather than demanding unreachable clamp arms.
Otherwise keep the scalar loop.

**Could:** extend the proven idiom to variable addends or wider operands.

**Won't:** reinterpret unsigned source words as signed, change checked
arithmetic, speculate potentially trapping work, or introduce a new BASIC
syntax.

### Given / When / Then

- Given signed words including -32768, -129, -128, -1, 0, 127, 128, 255,
  256 and 32767, when an eligible exact clamp is narrowed, then every stored
  byte equals the scalar result and the emitted kernel contains the matching
  PACKUSWB or PACKSSWB instruction.
- Given a non-multiple of the vector lane count, when the kernel runs,
  then its scalar tail writes precisely the remaining bytes.
- Given wrapping arithmetic before the clamp, when a word overflows,
  then the wrapped word is clamped, not the mathematical unbounded sum.
- Given a byte source and a representable constant bias, when the exact
  widened clamp is narrowed, then the saturated byte add/sub kernel is used
  and every output byte agrees with the scalar result.
- Given different bounds, overlapping storage, observable extra work,
  unsupported targets or optimization disabled, when compiling,
  then the original behavior is retained.

Instruction semantics reference: Intel® 64 and IA-32 Architectures Software
Developer’s Manual, Volume 2, PACKUSWB and PACKSSWB/PACKSSDW
(https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html).
Only instruction semantics are used; implementation is original and uses
the existing assembler.
