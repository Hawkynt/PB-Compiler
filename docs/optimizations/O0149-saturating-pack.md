# O0149 — Saturating narrowing and pack recognition

| | |
|---|---|
| **Status** | ⬜ Planned (the saturating instructions are implemented in the assembler — [R0004](R0004-asm-intrinsics.md)) |
| **Stage** | Emitter |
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

## Today

Two compares and two branches per element, and no vectorization (the body
branches).

## Planned

```asm
    movq    mm0, [si]        ; four words
    paddw   mm0, mm7         ; +40 per lane
    packuswb mm0, mm0        ; clamp to 0..255 and narrow, in one instruction
    movd    [di], mm0
```

## What it needs

- An **idiom recognizer** for the clamp shape in all its spellings (two `IF`s, a
  `MIN`/`MAX` pair, a `SELECT CASE`), producing a canonical "saturating narrow"
  node the vectorizer can lower.
- Signed and unsigned variants (`PACKSSWB` vs `PACKUSWB`) chosen by the clamp
  bounds.
- Exactness: saturation must reproduce the scalar clamp for **every** input,
  including the boundary values and the negative side — which is what makes the
  recognizer's bound matching strict rather than approximate.

## Acceptance specification

**Must:** recognize a counted near-array loop that clamps a signed 16-bit
value to the exact unsigned byte range (0..255) or signed byte range
(-128..127) before truncation. Preserve the signed word arithmetic before
the clamp, including wrapping addition; never replace it with saturating
arithmetic unless the two are proved equivalent. Recognize compare/select
and equivalent side-effect-free conditional control flow from IF, MIN/MAX
and SELECT CASE. Preserve the final FOR counter, element order, and all
observable stores. Use a scalar remainder without reading or writing beyond
the original trip count.

**Should:** reuse the native packed loop runtime and assembler; choose a
supported pack width, with no MMX state live across the return. Reject
unprofitable loops and any uncertain address, alias, side effect, overflow
check, non-exact bounds or escaping intermediate. Without SPEED and a
supported SIMD target retain scalar behavior.

**Could:** use a dedicated saturating add/sub instruction where range facts
prove that the operation has the same semantics.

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
- Given different bounds, overlapping storage, observable extra work,
  unsupported targets or optimization disabled, when compiling,
  then the original behavior is retained.

Instruction semantics reference: Intel® 64 and IA-32 Architectures Software
Developer’s Manual, Volume 2, PACKUSWB and PACKSSWB/PACKSSDW
(https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html).
Only instruction semantics are used; implementation is original and uses
the existing assembler.
