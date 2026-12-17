# O0256 — Vector select / blend

| | |
|---|---|
| **Status** | ✅ Implemented (constant-trip near word loops, MMX/SSE2) |
| **Stage** | Native IR + DOS runtime |
| **Source** | `Ir/Passes/PackedSelectVectorization.cs`, `Runtime/DosRuntime.PackedSelect.cs`, `Backend/RuntimeAbi.cs` |
| **Verified by** | `CodeGen/AutoVectorizeTests.cs`, `Ir/PackedSelectVectorizationTests.cs`, `tests/diff/VECSEL.BAS` |
| **Related** | [O0150](O0150-vector-compare-select.md), [O0051](O0051-ir-if-conversion.md), [R0004](R0004-asm-intrinsics.md) |
| **Split from** | [O0150](O0150-vector-compare-select.md) |

## Current coverage

O0150 implements contiguous word-array blends and zero-arm selections using MMX/SSE2 masks. More general select expressions and native blend selection remain separate.

## The idea

Per-lane conditional assignment — the vector form of `x = IF(c, a, b)` — lowers
to `PAND`/`PANDN`/`POR` over a compare-generated mask on MMX/SSE2, or to a native
blend instruction where one exists.

## Applies to

```basic
$CPU 80586 MMX
FOR i% = 0 TO 999
  IF a%(i%) > 0 THEN c%(i%) = a%(i%) ELSE c%(i%) = 0
NEXT
```

```asm
    movq    mm2, mm0
    pcmpgtw mm2, mm3         ; lane mask
    pand    mm0, mm2         ; keep where true, zero elsewhere
```

## What it needs

- The mask comes from [O0150](O0150-vector-compare-select.md); this entry is the
  **selection** step that consumes it.
- Both arms are evaluated for every lane, so they must be side-effect-free and
  trap-free — the same requirement as the scalar if-conversion.

## Contract (O0256)

- **Must:** under optimized SPEED compilation on a target with MMX or SSE2,
  replace a constant-trip, ascending unit-step loop selecting between two
  signed 16-bit array values (or zero) with a packed compare and bitwise blend.
  The compared arrays and selected arrays need not be the same.
- **Must:** preserve each word, including negative values, equality, zero,
  incomplete final vectors, and the final loop counter. Only compiler-owned
  near storage, fully in-bounds contiguous accesses, and identical or disjoint
  destination/source ranges qualify. Calls, checks, unknown addresses, shifted
  overlap, extra stores and other control flow keep the original scalar loop.
- **Must:** select only when the optimizer and SPEED gate are enabled.
- **Should:** use XMM on SSE2-capable targets, MMX otherwise, releasing MMX
  state before returning. Load unaligned vectors explicitly; never read beyond
  the trip count. A zero arm needs only a mask and one bitwise operation.
- **Could:** use a dedicated later-ISA blend instruction.
- **Won't:** introduce new vector widths, general expression speculation,
  unsigned ordering, dynamic trip counts or runtime alias versioning here.

Given a qualifying loop with mixed signed and equal lanes, when the native
optimizer runs, then the packed kernel must produce exactly the scalar
output. Given a zero arm or a partial vector, then the same lane semantics
apply without touching neighboring elements. Given an unsafe arm or disabled
gate, then no packed selection is emitted.

The instruction semantics are from the Intel 64 and IA-32 Software Developer's
Manual ([instruction reference](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html)):
`PCMPEQW` and `PCMPGTW` form all-zero/all-one word masks; `PANDN` computes
the complement of its first operand AND its second. The blend is
`(mask AND true) OR (NOT mask AND false)`. No external implementation code
is incorporated.
