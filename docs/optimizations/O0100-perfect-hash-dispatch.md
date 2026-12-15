# O0100 — Perfect-hash dispatch

| | |
|---|---|
| **Status** | ✅ Implemented (low-bit AND-mask family, cost-selected) |
| **Stage** | x86-16 instruction selection |
| **Source** | `Backend/InstructionSelector.Dispatch.cs`, `CodeGen/TargetCost.cs`, `Backend/MachineEmitter.cs` |
| **Tests** | `BackendSwitchTests`, `BackendSwitchDispatchTests`, `LongSubjectPerfectHashTests`, `PerfectHashDispatchCostTests`, `tests/diff/HASHCOST.BAS` |
| **Related** | [O0029](O0029-select-jump-table.md), [O0098](O0098-balanced-decision-tree.md), [O0099](O0099-bit-test-dispatch.md) |

## The idea

For a fixed set of case values with distinct low bits, an AND-mask indexes a
key-verified address table in constant time. The selector prices it against
an eligible dense table (O0029) and the balanced tree (O0098).

## Applies to

```basic
SELECT CASE scancode%
  CASE 16 : ...
  CASE 33 : ...
  CASE 50 : ...
  CASE 67 : ...
  CASE 84 : ...
  CASE 101 : ...
  CASE 118 : ...
  CASE 135 : ...
  CASE ELSE : ...
END SELECT
```

Eight keys over 16..135 have distinct low three bits; the dense table is
ineligible and the compact eight-slot hash wins over the tree.

## Shape

```asm
    ; AX holds the subject
    mov     cx, ax
    and     ax, 0007h
    shl     ax, 1
    mov     bx, ax
    cmp     cx, [KeyTable+bx]
    jne     Default
    jmp     word ptr [JumpTable+bx]
```

## Specification

**Must:** under SPEED only, consider the smallest collision-free low-bit mask
from 3 through 8 bits for at least eight distinct normalized keys. A dense table
remains eligible under its existing span and density limits. Compare estimated
worst-path dispatch cycles and static footprint, using `TargetCost` for the CPU
tier. Prefer the existing alternative on ties. Range and membership-mask
selection retain priority; SIZE and optimization OFF do not select a hash.

The cost is estimated cycles plus a static footprint surcharge (one score unit
per started 16 bytes on prefetch-bound tiers, 32 on later tiers). The tree costs
one compare/branch per level, including the deepest level, plus a representative
half mispredict penalty per level on predicting cores. Estimate ten bytes per
tree node. The dense table has a bounds check and one indexed jump, with two
bytes per slot; the hash has a mask, key verification and indexed jump, with
four bytes per slot. The two tables have fixed dispatch-code estimates of 16
and 24 bytes respectively. These are heuristic scores, not measured timings.
When no eligible hash wins, preserve the existing table/tree/chain selection.

**Must:** verify the complete key before jumping; empty slots target the default,
and a colliding non-member must not match. For a 32-bit subject, only keys equal
to the sign extension of their low word are eligible. Compare the actual high
word to the sign extension before the 16-bit hash; otherwise go to the default.
The guard adds to the estimated hash cost. A sparse wide switch without a winning
hash retains the existing high/low equality dispatch. Keep live registers safe.

**Should:** cover shape and execution with deterministic tests, including all
members, non-members, empty slots, wide aliases, both optimizer modes and all
SELECT-capable dialects. BASICA and GW-BASIC have no SELECT CASE construct.
The native PB35/PB36 oracle fixture is included in the differential battery. **Could:** refine estimates with measurements in future.
**Won't:** introduce new hash families or alter SIZE's existing table compression.

### Observable behavior

- Given eight sparse keys separable by three low bits, when SPEED selects a
  compact hash, then the correct arm is selected and colliding non-members miss.
- Given eight sparse keys requiring an oversized 256-slot hash, when the tree is
  cheaper, then the tree is emitted instead and answers identically.
- Given an eligible dense table and hash, when the dense table is cheaper, then
  retain the dense table; a sufficiently compact hash may win on footprint.
- Given a LONG/DWORD subject whose low word aliases a key, when its high word
  does not match sign extension, then the default is taken.
- Given SIZE or optimization OFF, when compiling the same set, then no perfect
  hash is emitted and observable output is unchanged.

## Declined alternatives

**The other hash families are declined, not pending.** The search covers the
`AND`-mask family only, and the obvious extensions — multiply-shift
(`(k * a) >> s`) and modulus (`k MOD p`) — would be slower than what they replace
on every tier this compiler emits for. Their whole purpose is value sets whose low
bits collide at every width, and the fallback for those is the decision tree
([O0098](O0098-balanced-decision-tree.md)), which is cheap here: eight keys is
three compares.

Priced against that tree, using `TargetCost`'s own `Mul16Cycles`/`Div16Cycles` and
era-typical figures for the rest:

| tier | tree (3 cmp) | mul-shift hash | `MUL` alone | `DIV` alone |
|---|---|---|---|---|
| 8086 | 36 | 170 | 124 | 154 |
| 286 | 27 | 47 | 21 | 22 |
| 386 | 18 | 30 | 12 | 27 |
| 486 | 9 | 25 | 15 | 40 |
| Pentium | 6 | 18 | 11 | 25 |
| P6 | 6 | 11 | 4 | 20 |

The tree wins everywhere — by 4.7× on an 8086 and still 1.8× on a P6. The
conclusion does not rest on the softer numbers either: on an 8086 the `MUL` term
*alone* is 3.4× the entire tree, and the `DIV` term alone is 4.3×.

What makes the `AND`-mask family pay is precisely that it is not a multiply — an
`AND` and a `SHL`, then the table. A hash is only worth a multiply where branches
cost more than arithmetic, and none of these targets is that machine. Revisit this
only alongside a target where a mispredict outweighs a `MUL`.

## References

- [LLVM switch lowering cost discussion](https://lists.llvm.org/pipermail/llvm-commits/Week-of-Mon-20251027/1763930.html) — conceptual comparison of tree and table costs; no upstream code reused.
- [8086 flow-control timing notes](https://sercankulcu.github.io/files/microprocessors/notes/Chapter_07_Flow_Control_Lecture_Notes.html) — relative cost of branches and indexed indirect jumps; the estimates here are deliberately approximate.
