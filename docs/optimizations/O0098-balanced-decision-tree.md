# O0098 — Sparse `SELECT` → balanced decision tree

| | |
|---|---|
| **Status** | ✅ Implemented (sparse trees with cost-gated dense table leaves) |
| **Stage** | x86-16 instruction selection |
| **Source** | `Backend/InstructionSelector.Dispatch.cs` — `TryTreeDispatch`, `TryWideTreeDispatch`, `FindDispatchClusters` |
| **Gate** | `$OPTIMIZE SPEED` |
| **Verified by** | `BackendSwitchTests`, `BackendSwitchDispatchTests`, `SelectJumpTableTests`, differential battery `SELCLUS.BAS` |
| **Related** | [O0029](O0029-select-jump-table.md), [O0099](O0099-bit-test-dispatch.md), [O0100](O0100-perfect-hash-dispatch.md) |

## The idea

A sparse `SELECT CASE` with at least eight distinct points uses a balanced
binary decision tree rather than a linear compare chain. For a word switch,
the selector first tries the existing range, mask, whole-table and perfect
hash shapes. Wide switches first try their existing whole-table path.
The tree is selected only when these cheaper shapes decline.

A sparse switch can still contain locally dense windows. Replace a profitable
window with a guarded jump table leaf, leaving isolated cases as point leaves.
The ordered leaves are split at their median; dispatch requires logarithmic
partition decisions plus a terminal equality test or indexed jump.

## Cost gate

The whole-switch table is tried first (span ≤ 256, density ≥ 25%). A
cluster costs a tree decision plus an indexed jump; the corresponding tree
points cost approximately ceil(log2 k) decisions.

| tier | table path | k=8 | k=16 | k=32 | k=64 | minimum k |
|---|---:|---:|---:|---:|---:|---:|
| 8086 / 186 | 48 | 36 | 48 | 60 | 72 | 17 |
| 286 | 29 | 27 | 36 | 45 | 54 | 9 |
| 386 | 20 | 18 | 24 | 30 | 36 | 9 |
| 486 | 11 | 9 | 12 | 15 | 18 | 9 |
| Pentium / P6 | 8 | 6 | 8 | 10 | 12 | 17 |

These are era-typical estimates, not measured timings. The 186 uses the
conservative baseline threshold. Scan sorted, distinct points left to right,
taking the longest qualifying window starting at the current point, or
keeping the point alone if no window qualifies. Each window has at most
256 entries and at least 25% density. This bounds the search and avoids
paying for tables containing too few points to beat the tree.

## Implementation and safety

- **Must:** preserve first-match-wins, default and missing default, signed
  word ordering and the full 32-bit subject. Normalize values to signed
  bit patterns before sorting. Duplicate cases are claimed in source order.
- **Must:** only SPEED may cluster. Holes route to the default. Keep the
  existing median-point word tree when no cluster qualifies.
- **Should:** preserve whole-table and hash priority and reuse table emission.
- **Could:** consider profile weights or globally optimal partitioning later.
- **Won't:** change SIZE/OFF dispatch policy or add dependencies.

A word table leaf subtracts its minimum from AX and checks the unsigned
index before jumping. A wide leaf subtracts the minimum from both words
with SUB/SBB, verifies a zero high word and then checks the unsigned index.
Wide partitions compare the high words signed and, when equal, the low
words unsigned. Wide point leaves compare both words for equality. This
prevents an out-of-range LONG or DWORD from aliasing a case by its low word.
The complete subject stays intact until a terminal leaf; table register
clobbers and CFG successors are recorded using the existing machinery.

## Given / When / Then

Given a profitable cluster with distant outliers and colliding low bytes,
when selected for SPEED, then a guarded indexed jump and partition branches
are present. Given a cluster one case below the target threshold, then no
cluster table is present. Given holes, duplicate cases, negative and wide
values, then the selected arm agrees with the unoptimized chain.

The selector tests inspect table entries, threshold boundaries and allocation;
execution tests compare the expected output and both optimizer modes over
the dialects supporting SELECT CASE. The differential fixture exercises
dense windows, sparse outliers and a wide window crossing a word boundary
against the genuine DOS compiler.

## Reference

The cost policy comes from issue #361 and the existing O0029 table rules.
[LLVM switch lowering](https://llvm.org/docs/doxygen/SwitchLoweringUtils_8cpp_source.html)
documents the general cluster concept; the implementation is independent and
reuses this repository's selector and table emitter, not LLVM code.
