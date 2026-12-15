# O0101 — Jump-table sharing and compression

| | |
|---|---|
| **Status** | 🟡 Partial (the byte-index-into-address-table compression is emitted under `$OPTIMIZE SIZE`; the shared range check and the byte-*offset* table are not) |
| **Stage** | Emitter |
| **Related** | [O0029](O0029-select-jump-table.md), [O0067](O0067-if-chain-jump-table.md), [P0006](P0006-header-squeeze.md) |
| **Split into** | [O0247](O0247-jump-table-entry-compression.md) |

## The idea

Two refinements to the existing jump table:

1. **Shared range checks.** Adjacent or nested dispatches over the same subject
   each emit their own `SUB`/`CMP`/`JA` guard. When the second dispatch is
   dominated by the first's in-range path, its guard is redundant.
2. **Compressed entries.** A word per target is the general case, but a table
   whose targets all lie within 256 bytes of a base can use **byte offsets**,
   halving the table; a table with few distinct targets can index a second,
   smaller table of addresses.

## Applies to

```basic
SELECT CASE k%
  CASE 0 TO 7
    SELECT CASE k%          ' the subject is already proven in 0..7
      CASE 0 : ...
      CASE 1 : ...
      ...
    END SELECT
END SELECT
```

## Today

```asm
    ; outer guard
    cmp     ax, 0007h
    ja      Default
    ; inner guard, on a value already proven in range
    cmp     ax, 0007h
    ja      Default2
    shl     ax, 1
    jmp     word ptr [Table+bx]
Table:
    dw      Arm0, Arm1, ...   ; 2 bytes per entry
```

## Planned

```asm
    cmp     ax, 0007h
    ja      Default
    mov     bx, ax
    mov     bl, [Table+bx]    ; 1 byte per entry
    add     bx, offset Base
    jmp     bx
Table:
    db      Arm0-Base, Arm1-Base, ...
```

## Now

The **few-distinct-targets** compression ships (`TryEmitSelectJumpTable`,
`CodeGenerator.cs`). The dispatch builds the span→target map as usual, but when the
distinct targets `K` are few enough that a byte index table plus a `K`-entry address
table is smaller than the word table (`span + 2K < 2·span`, i.e. `span > 2K`) and
`$OPTIMIZE SIZE` is on, it emits `MOV BL, [ByteTable+BX]` (the byte slot, `BH`
stays 0 since the span is ≤ 256) then `JMP [AddrTable+BX*2]`. The byte table is one
byte per span slot; the address table one word per distinct arm (plus the default).
Under `$OPTIMIZE SPEED` (or no size pressure) the plain word table stays — the extra
per-dispatch load is not worth the bytes. The word-table path is byte-for-byte the
same as before (the golden gate and `DIFF62.BAS` differential are unmoved), so only
the size-directed output changes; verified by a self-differential DOSBox run of a
wide-span, three-arm SELECT identical to `$OPTIMIZE OFF`, plus a regression test
that the byte-index load appears under SIZE and not under SPEED.

## Still planned

- **Shared range checks.** Adjacent or nested dispatches over the same subject each
  emit their own `SUB`/`CMP`/`JA` guard; the range fact from
  [O0016](O0016-value-fact-analysis.md) (which already narrows a `SELECT` subject
  per arm) would let a dominated second guard drop.
- **Byte-offset tables** (targets all within 256 bytes of a base → a `db` of
  offsets), which need the arm span known before the table is written — a second
  layout pass, or a conservative estimate plus relaxation like
  [O0035](O0035-jump-relaxation.md).

## Requirements and acceptance (issue #364)

- **Must:** preserve first-match case semantics, holes, default, signed and unsigned subject widths, and the full LONG value.
- **Must:** omit the dense-table bounds guard when the entire range of the same SSA subject at the dispatch lies in the table window. Keep normalization even if the check is redundant. A non-default switch edge with no other incoming predecessor may prove the convex hull of its case values; a default edge or join with another predecessor must not provide such a proof. Unknown or changed subjects keep their guards.
- **Must:** under SIZE, allow unsigned byte offsets from the lowest target address when all targets fit in 0..255 bytes, including default entries. Use actual layout and save total dispatch plus table bytes; retain a word or byte-index table otherwise. SPEED must not acquire the extra address reconstruction.
- **Should:** reuse range analysis, dispatch selection and assembler relaxation.
- **Could:** reconsider an initially too-wide candidate after other layout shrinkage.
- **Won't:** share mutable memory facts, remove normalization, alter hash verification, or introduce a new relocatable object format.

### Given/when/then

- Given a dominating range proof or grouped switch arm over the same SSA subject, when a dense table fits that range, then its redundant comparison and branch are absent; when the proof is missing or insufficient, the guard remains.
- Given a normalized LONG subject proven inside the window, when selecting a dense table, then both guards may be omitted; otherwise both are retained.
- Given SIZE and a profitable byte-offset table, when the final layout puts every target within 255 bytes of the base, then the dispatch loads a byte, adds the base and jumps indirectly; given a wider layout or SPEED, retain an address table.
- Given any subject, including below/above the range, holes and negative values, when optimized and unoptimized programs execute, then observable output agrees.
- Given a relocatable or independently reordered object image, when a byte-offset encoding cannot be represented safely by its relocation metadata, retain the existing relocatable address table.

The production path is now the routed IR backend rather than the retired direct
emitter. Use the existing SSA interval analysis and machine dispatch selector.
The bounded index ensures BH is zero before loading BL; the base is added to BX
before a near register-indirect JMP.

### References

Original implementation using the repository's LGPL-3.0-or-later code and
specification; no third-party implementation code is copied. See Intel's
[ASM86 language reference](https://studylib.net/doc/27818999/121703-003-asm86-language-reference-manual-nov83)
for instruction forms and [LLVM LazyValueInfo](https://llvm.org/doxygen/classllvm_1_1LazyValueInfo.html)
for the analogous edge-range query design.
