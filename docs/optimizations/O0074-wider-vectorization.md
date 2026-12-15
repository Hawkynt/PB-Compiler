# O0074 — Wider auto-vectorization

| | |
|---|---|
| **Status** | ⬜ Planned (the recognizer and all four encodings exist; the pattern set is narrow) |
| **Stage** | Emitter |
| **Related** | [O0026](O0026-auto-vectorization.md), [R0004](R0004-asm-intrinsics.md), [C0001](C0001-386-codegen.md) |

## Acceptance specification

**Must:** use the existing native SSA pass, target feature and SPEED gates;
preserve scalar results, the final FOR counter, error behavior, and unrelated
memory. A packed operation must have at least eight trips and one whole vector.
All addresses must be near, affine and non-overlapping or exactly in-place.
Integer arithmetic wraps at the declared lane width; no floating-point or
saturating reductions are permitted.

**Given** a constant counted loop over 1-, 2- or 4-byte integer elements,
**when** its sole store is an unchecked elementwise add or subtract,
**then** emit the corresponding packed lane operation for the declared SIMD
width and process the remainder in scalar order. Bitwise operations are also
lane-independent; word multiplication retains its existing support.

**Given** a loop-invariant word operand, **when** the same word operation is
applied to each source element, **then** broadcast the operand and preserve
operand order, including subtraction. **Given** an associative integer
reduction, **when** the accumulator and its initial value are proven safe,
**then** combine partial lanes and the scalar remainder exactly once.

**Should:** recognize variable trip counts with a guarded runtime count and
compare/select loops with a proven equivalent mask. **Could:** extend
broadcasts and reductions to other supported lane widths. **Won't:** speculate
about aliasing, unchecked bounds, floating point reassociation or checked
arithmetic.

Reference: [Intel instruction set reference](https://intel.github.io/SDM/instruction/PADDB-PADDW-PADDD-PADDQ.html)
for packed wrap semantics; [LLVM vectorization overview](https://llvm.org/docs/Vectorizers.html)
for legality and scalar epilogues. No upstream implementation code is reused.

## The idea

[O0026](O0026-auto-vectorization.md) vectorizes exactly one shape:
`c(i) = a(i) OP b(i)` over rank-1 static 2-byte arrays with a constant trip
count. The infrastructure — MMX/SSE2/AVX/AVX-512 encoders, the `$CPU` feature
gate, the scalar tail, the wrap-correctness argument — carries much more:

- **reductions** — `s = s + a(i)` becomes a packed accumulate plus a horizontal
  add at the end;
- **scalar operand** — `c(i) = a(i) * k` with `k` broadcast into every lane;
- **4-byte elements** (`LONG`/`DWORD`) via `PADDD`/`PSUBD`;
- **byte elements** via `PADDB`/`PSUBB` for graphics masks;
- **variable trip counts**, with the tail computed at run time instead of
  unrolled at compile time;
- **compare/select shapes** — `IF a(i) > b(i) THEN c(i) = …` via
  `PCMPGTW` + `PAND`/`PANDN`.

## Applies to

```basic
$CPU 80586 MMX
$OPTIMIZE SPEED
DIM a%(0 TO 999), i%, s%
FOR i% = 0 TO 999
  s% = s% + a%(i%)          ' a reduction: not vectorized today
NEXT
```

## Planned

```asm
    pxor    mm1, mm1              ; four partial sums
Top:
    movq    mm0, [si]
    paddw   mm1, mm0
    add     si, 8
    loop    Top
    ; horizontal add of the four lanes, then the scalar tail
```

## What it needs

- **Reduction legality**: the partial sums wrap per lane exactly as the scalar
  accumulator would only because addition is associative modulo 2¹⁶ — true for
  `+`, `XOR`, `AND`, `OR`, but *not* for a saturating or float operation.
- A run-time tail for variable trip counts (the current tail is fully unrolled,
  which needs a constant remainder).
- The same gates as today: off under `$ERROR` checking, off when SI/DI are
  register-resident, scalar below 8 trips.
