# O0216 — UDT self-compare folding

| | |
|---|---|
| **Status** | ⬜ Not implemented on the IR path |
| **Stage** | — |
| **Source** | None. A whole-UDT compare lowers to `rt_mem_compare` (`Ir/IrLowering.cs` — `LowerUdtComparison`), which nothing folds when both addresses are the same |
| **Gate** | `--optimize` |
| **Verified by** | `tests/diff/DIFF34.BAS` |
| **Split from** | [O0015](O0015-udt-zero-cost.md) |

## What it is

`rec = rec` as an **expression** folds to its constant truth: `-1` for `=`, `0`
for `<>`. A memory comparison of identical bytes is always equal.

The optimizer must eliminate the runtime byte comparison before aggregate
scalarization when both operands designate the same string-free record.
The ordinary lowering still emits `rt_mem_compare` and the BASIC signed
truth conversion; a proven self-compare replaces the byte-compare result
with zero, which the existing integer simplifier turns into BASIC truth.

## Requirements (MoSCoW)

- **Must:** Given a string-free record and identical proven IR addresses,
  when optimized, then `=` yields `-1`, `<>` yields `0`, and no memory compare remains.
- **Must:** Given distinct or unproven addresses, a string-bearing record
  (including nested fields), or optimization disabled, retain the normal comparison.
- **Must:** Preserve operand evaluation, including calls and bounds checks;
  never infer identity merely from matching source text.
- **Should:** Recognize the same base with matching constant byte offsets,
  including nested record fields and statically addressed array elements.
- **Could:** Recognize more complex equivalent address expressions through existing SSA simplification.
- **Won't:** Introduce field-wise numeric comparison or new alias assumptions.

The runtime contract is byte comparison (`runtime/pbc_rt.c`, `rt_mem_compare`),
consistent with [the C memcmp contract](https://en.cppreference.com/w/c/string/byte/memcmp.html).
No external implementation code is reused.

## Sample

```basic
DIM r AS Rec
IF r = r THEN PRINT "always"
```

## Without / with

```asm
    lea     si, [r]          ; without: a full memcmp against itself
    lea     di, [r]
    mov     cx, 0003h
    repe    cmpsw
    ...

    mov     ax, 0FFFFh       ; with
```

## Why it is safe

Unlike a floating-point self-comparison, this is **NaN-immune**: the UDT compare
is a byte comparison, not a numeric one, so identical storage always compares
equal regardless of the bit patterns it holds. Structural lvalue identity
(`SameLValue`) is required, and string-bearing types are excluded.
