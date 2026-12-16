# O0101 — Jump-table sharing and compression

| | |
|---|---|
| **Status** | ✅ Implemented (dominated dense-table guards; profitable byte-index and final-layout byte-offset tables under SIZE) |
| **Stage** | Emitter |
| **Source** | `Ir/Analysis/IrRangeAnalysis.cs` — `CollectSwitchFacts`, `RangeAt`; `Backend/InstructionSelector.Dispatch.cs` — `IsTableIndexProven`; `Backend/MachineEmitter.cs`; `Asm/Assembler.JumpTables.cs` |
| **Gate** | `--optimize` (range proofs); `$OPTIMIZE SIZE` (compression) |
| **Verified by** | `JumpTableCompressionTests`, `JumpTableRelaxationTests`, `BackendSwitchDispatchTests`, `SelectJumpTableTests`, `DIFF62.BAS` (dense dispatch differential) |
| **Related** | [O0029](O0029-select-jump-table.md), [O0067](O0067-if-chain-jump-table.md), [P0006](P0006-header-squeeze.md) |
| **Split into** | [O0247](O0247-jump-table-entry-compression.md) |

## The idea

Two refinements to the existing jump table:

1. **Shared range checks.** If the second dispatch's entire SSA subject range
   is already inside its table window, only the normalization is necessary.
2. **Compressed entries.** A word per target is the general case. A table
   whose targets all lie within 256 bytes of a base can use byte offsets;
   a table with few distinct targets can index a smaller table of addresses.

## Applies to

```basic
SELECT CASE k%
  CASE 0 TO 7
    SELECT CASE k%          ' the subject is already proven in 0..7
      CASE 0 : PRINT "zero"
      CASE 1 : PRINT "one"
      CASE 2 : PRINT "two"
      CASE 3 : PRINT "three"
      CASE 4 : PRINT "four"
      CASE 5 : PRINT "five"
      CASE 6 : PRINT "six"
      CASE 7 : PRINT "seven"
    END SELECT
END SELECT
```

## Without O0101

```asm
    cmp     ax, 0008h       ; outer guard
    jae     Default
    ; inner guard, on a value already proven in range
    cmp     ax, 0008h
    jae     Default2
    mov     bx, ax
    shl     bx, 1
    jmp     word ptr [Table+bx]
Table:
    dw      Arm0, Arm1, ...
```

## With O0101 (SIZE and nearby arms)

```asm
    cmp     ax, 0008h
    jae     Default
    ; no second guard; the same subject is in range
    mov     bx, ax
    mov     bl, [Table+bx]
    add     bx, offset Base
    jmp     bx
Table:
    db      Arm0-Base, Arm1-Base, ...
```

## Requirements and acceptance (issue #364)

- **Must:** preserve first-match case semantics, holes, default, signed and unsigned subject widths, and the full LONG value.
- **Must:** omit the dense-table bounds guard when the entire range of the same SSA subject at the dispatch lies in the table window. Keep normalization even if the check is redundant. A non-default switch edge with no other incoming predecessor may prove the convex hull of its case values; a default edge or an individual arm with an alternate predecessor must not provide such a proof. At a join of several in-range arms, the dominating switch proves the union's hull only if its default cannot reach the join without executing that switch again. Unknown or changed subjects keep their guards.
- **Must:** under SIZE, allow unsigned byte offsets from the lowest target address when all targets fit in 0..255 bytes, including default entries. Use actual layout and save total dispatch plus table bytes; retain a word or byte-index table otherwise. SPEED must not acquire the extra address reconstruction.
- **Should:** reuse range analysis, dispatch selection and assembler relaxation.
- **Should:** reconsider an initially too-wide candidate after its own or other layout shrinkage.
- **Won't:** share mutable memory facts, remove normalization, alter hash verification, or introduce a new relocatable object format.

### Given/when/then

- Given a dominating range proof or grouped switch arm over the same SSA subject, when a dense table fits that range, then its redundant comparison and branch are absent; when the proof is missing or insufficient, the guard remains.
- Given a normalized LONG subject proven inside the window, when selecting a dense table, then both guards may be omitted; otherwise both are retained.
- Given SIZE and a profitable byte-offset table, when the final layout puts every target within 255 bytes of the base, then the dispatch loads a byte, adds the base and jumps indirectly; given a wider layout or SPEED, retain an address table.
- Given any subject, including below/above the range, holes and negative values, when optimized and unoptimized programs execute, then observable output agrees.
- Given a relocatable or independently reordered object image, when a byte-offset encoding cannot be represented safely by its relocation metadata, retain the existing relocatable address table.

## Implementation and safety

The production path is the routed IR backend rather than the retired direct
emitter. `IrRangeAnalysis` records the hull of grouped non-default switch edges
with a single predecessor, as well as existing conditional-branch facts.
For adjacent dispatches rejoining multiple cases, the selector also queries
`RangeFromSwitchContinuations`, which excludes a path from the dominating
switch's default to the later dispatch without re-entering the earlier switch.
`IsTableIndexProven` queries the same SSA condition in its own block. The
range must fit completely into the signed bit-pattern ordering of the table;
unsigned intervals crossing the sign boundary are conservatively rejected.
The subject may still need a SUB to become a zero-based index. For a LONG the
full-width subtraction remains; only a proven window allows both guards to go.

Under SIZE, the existing byte-index table uses one byte per span slot and one
word per distinct target when `span > 2K`. After the assembler's existing
shrink passes, the byte-offset alternative compares the whole candidate's
encoded size, not merely its table length. The normalized index ensures BH
is zero. Loading BL, adding a common base and jumping through BX recovers
the same address; the unsigned offsets are resolved only after all cuts, so
later shrinking cannot stale an earlier table. Unknown or overly wide spans,
unprofitable replacements, and independently relocatable objects retain their
ordinary table. The span accounts for the candidate's own shrink, and the relaxation iterates
to a fixpoint so another table's shrink can make a previously wide span fit.

### References

Original implementation using the repository's LGPL-3.0-or-later code and
specification; no third-party implementation code is copied. See Intel's
[ASM86 language reference](https://studylib.net/doc/27818999/121703-003-asm86-language-reference-manual-nov83)
for instruction forms and [LLVM LazyValueInfo](https://llvm.org/doxygen/classllvm_1_1LazyValueInfo.html)
for the analogous edge-range query design.

Byte-offset tables are documented as [O0247](O0247-jump-table-entry-compression.md).
