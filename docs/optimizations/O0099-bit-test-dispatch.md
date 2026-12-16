# O0099 — Bit-test dispatch for small constant sets

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR middle end + x86-16 back end |
| **Source** | `Ir/Passes/SwitchFormation.cs`; `Backend/InstructionSelector.Dispatch.cs`; `CodeGen/TargetCost.cs` |
| **Gate** | `--optimize`, with SPEED or SIZE as described below |
| **Verified by** | `BackendDialectDifferentialTests`, `BackendSwitchDispatchTests`, `SelectJumpTableTests`, `LongSubjectBitMaskTests`, `TargetCostTests`, `SelfDifferentialTests`, `tests/diff/O0099.BAS` |
| **Related** | [O0029](O0029-select-jump-table.md), [O0098](O0098-balanced-decision-tree.md), [O0032](O0032-short-circuit-conditions.md), [O0174](O0174-target-cost-models.md) |

## Specification

Membership in a small constant set, such as `CASE 1, 3, 5, 9` or
`IF k% = 1 OR k% = 3 OR k% = 5 THEN`, can be answered by a compile-time mask.

- **Must:** preserve the first matching arm, default behavior, and observable
  output with optimization enabled or disabled; the subject is evaluated once.
- **Must:** consider a mask only for at least three distinct values reaching
  one destination, with a non-contiguous window of at most 16 values (32 on
  386+). A contiguous word set retains the range optimization.
- **Must:** normalize by the minimum and reject out-of-window values before
  shifting; for a 32-bit subject subtract the minimum from both words, and
  reject a nonzero normalized high word before testing the low word.
- **Must:** when the dense table also qualifies, ask the target cost model.
  SIZE compares the estimated mask instructions against the actual selected
  table form, including its embedded data. SPEED retains the mask on 286+
  but prefers a table on the 8086 tier when its worst-case dispatch is faster.
  Balanced retains the existing table choice. A tie favors the table.
- **Should:** retain the existing SPEED mask for a set that does not qualify
  for a table; other cases use the existing dispatch fallbacks.
- **Could:** refine the representative cycle costs with profile information.
- **Won't:** introduce multi-destination masks, new instructions, or change
  range, hash, and decision-tree selection beyond this competition.

## Observable behavior

Given a runtime INTEGER selector and one arm containing 1, 3, 5, 9,
when compiled for SIZE, then a mask replaces the indexed jump and no table
bytes are needed. All members reach that arm; holes, negatives and values
outside the window reach the default. Under 8086 SPEED the dense table wins;
with optimization disabled neither optimized dispatch is selected.

Given a window of 17..32 values, when compiled for SIZE on a 386 or later,
then a 32-bit mask may replace the table. On an earlier CPU the mask is
unavailable. Given a LONG subject, when its low word matches a member but
its high word differs, then it must not match that arm.

Given several destinations, a contiguous word range, or an unsupported
window, when selecting dispatch, then the existing alternative remains.

## Lowering

```basic
DIM k%
INPUT k%
SELECT CASE k%
  CASE 1, 3, 5, 9 : PRINT "member"
  CASE ELSE : PRINT "other"
END SELECT
```

Without optimization this is an equality chain. The mask path normalizes
the minimum to zero and encodes bits 0, 2, 4 and 8:

```asm
    sub     ax, 1
    cmp     ax, 8
    ja      NotMember
    mov     cx, ax
    mov     ax, 0115h
    shr     ax, cl
    test    ax, 1
    jnz     Member
    jmp     NotMember
```

The unsigned guard is essential: a wrapped negative or an oversized
index must never turn into a valid shift count. The same membership
representation handles OR of equalities and its AND-of-inequalities
complement after switch formation.

## Cost model

The normalization and bounds guard are common to the candidates. Budget
15 bytes for the remaining word-mask sequence and 22 for the operand-size
prefixed mask (including both outgoing branches); the plain table needs
8 instruction bytes plus two bytes per value, and the compressed one
12 instruction bytes plus one byte per value and two words for the member
and default addresses. These are conservative instruction-size estimates,
not a promise about final branch relaxation or allocation.

The 8086 variable shift costs 8 + 4 per count, so compare the worst case
against the indexed memory jump; later cores retain the existing mask
preference to avoid a data load and an indirect transfer. This is a
representative policy, not a measured cycle guarantee on every later CPU.

References: [Intel 8086 Family User's Manual, instruction set reference
data](https://bitsavers.trailing-edge.com/components/intel/8086/9800722-03_The_8086_Family_Users_Manual_Oct79.pdf),
[LLVM TargetLowering](https://www.llvm.org/docs/doxygen/classllvm_1_1TargetLowering.html)
(public suitability queries for bit tests and jump tables). The policy and
implementation are derived from the repository's existing emitted sequences;
no external implementation code is reused.
