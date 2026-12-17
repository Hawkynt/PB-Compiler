# O0215 — UDT self-copy elision

| | |
|---|---|
| **Status** | ✅ Implemented on the optimizing IR path |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/AggregateBlockScalarization.cs` — `TryScalarizeCopy`; `Ir/Analysis/IrPointerIdentityAnalysis.cs`; `Ir/IrLowering.cs` — `CopyBlock` |
| **Gate** | `--optimize` |
| **Verified by** | `O0215UdtSelfCopyTests`; `tests/diff/DIFF34.BAS` |
| **Split from** | [O0015](O0015-udt-zero-cost.md) |

## What it is

`rec = rec`, where both sides are the structurally identical non-string lvalue,
copies a block onto itself. It is a pure no-op and is not emitted at all.

The pattern is rare in hand-written source and routine after inlining and
specialization, where a copy's source and target become the same designator.

The IR implementation must remove a non-volatile raw record copy when its
source and destination have provably identical storage addresses. SSA value
numbering can establish identity after inlining or specialization; constant
byte offsets may also prove identity. The address evaluations themselves are
not removed by this rule: observable calls and bounds checks remain. A shared
SSA address in the ordinary far-array heap also qualifies. Unknown or explicit
segmented/paged storage identities remain conservative. The existing aggregate
scalarization pass runs to a fixed point with GVN, before late copy expansion.
The lowering records ownership-sensitive copies on the call; cloning and IR
unit version 5 preserve that flag. Earlier unit versions remain readable but
retain self-copies conservatively because they lack the ownership fact.

## Requirements (MoSCoW)

- **Must:** eliminate a whole-record self-copy on the optimizing IR path,
  including ordinary local/global records, BYREF records and array elements
  with proven identical addresses.
- **Must:** retain distinct or merely possibly-aliasing copies, volatile
  transfers and copies of records containing dynamic string/FLEX handles,
  including nested fields. Keep faithful (non-optimizing) IR unchanged.
- **Should:** preserve the lowering's ownership exclusion across inlining
  and linked IR units; do not infer equality from a shared base alone.
- **Could:** expose subsequent dead address arithmetic to ordinary DCE.
- **Won't:** change record layout, string ownership, comparison, or paged
  storage mapping semantics.

## Observable behavior

- Given a plain record or array element, when it is assigned to itself with
  optimization enabled, then the copy disappears and the bytes are unchanged.
- Given two different elements or BYREF parameters that only may alias,
  when a record is copied, then the transfer is retained.
- Given a volatile transfer, an ownership-sensitive record or an address
  calculation with effects, when optimizing, then its effects are preserved.
- Given the same source with optimization disabled, when lowered, then the
  original copy remains.

Reference: [LLVM Language Reference — llvm.memcpy](https://llvm.org/docs/LangRef.html#llvm-memcpy-intrinsic)
allows equal source and destination addresses and distinguishes volatile copies.
The implementation uses the repository's IR and analyses, not external code.

## Sample

```basic
TYPE Rec
  a AS INTEGER
  b AS LONG
END TYPE
DIM r AS Rec
r = r
```

## Without / with

```asm
    lea     si, [r]          ; without
    lea     di, [r]
    mov     cx, 0003h
    rep     movsw

    ; with: nothing
```

## Why it is safe

Only proven identical stable storage addresses qualify; a common base alone
is not proof (`a(i) = a(j)` can copy different elements). Inline fixed strings
are ordinary record bytes. Dynamic-string/FLEX handles, including nested
fields, are excluded because their assignment may carry ownership effects.
