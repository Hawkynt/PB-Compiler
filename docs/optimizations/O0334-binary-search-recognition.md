# O0334 — Binary-search recognition

| | |
|---|---|
| **Status** | 🟡 Partial — constant-progression searches over immutable 8/16-bit integer tables, raw fixed-width records and borrowed string views; native target-aware dispatch selection; mutable/dynamic string searches and a vintage-oracle fixture remain |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/StaticSearchRecognition.cs`, `Ir/Passes/ReadOnlyGlobals.cs`, `CodeGen/TargetCost.cs` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Verified by** | `StaticDispatchOptimizationTests`, `FixedRecordSearchRecognitionTests`, `StringSearchRecognitionTests`, `PerfectHashStaticSearchTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0073](O0073-algorithmic-idiom-catalog.md), [O0098](O0098-balanced-decision-tree.md), [O0335](O0335-perfect-hash-data.md) |

## The idea

A linear scan over **compile-time-sorted constant data** is O(n) for no reason:
the compiler knows the data is sorted, because it emitted it. Replacing the scan
with a binary search is a pure algorithmic upgrade.

## Implemented

`StaticSearchRecognition` matches a counted loop with a constant non-wrapping induction progression
whose body loads one element from a constant read-only integer table and compares it for equality
with a loop-invariant key. Both the direct `EQ -> found` form and the canonical
inverted `NE -> continue` form are accepted.

A search may either return the matching index directly or feed it into the
single result phi produced when an assigned result variable has been promoted by
`mem2reg`. In the latter form the rewrite creates explicit hit/failure
predecessors for that phi, so the original failure value and any continuation
after the search are preserved while the loop blocks disappear.

Without a native cost model, for sorted unique sets of at least eight keys the pass emits an acyclic balanced
decision tree. The ordering predicate follows the table element's signedness,
even when the search key uses a storage-compatible signed/unsigned IR type.
A repeated integer key keeps only its earliest visited index ([O0073](O0073-algorithmic-idiom-catalog.md)):
a later copy can never be the first match, so the remaining keys are unique and
any form below applies to them. Fixed records and string views still reject
duplicates. Only visited indices participate; descending key order is reversed
with its original indices intact. Element-indexed and scaled byte-addressed
integer tables, including losslessly widened counters, are accepted.

Fixed-width raw records use the existing non-consuming `rt_mem_compare` ABI;
the tree compares the invariant key against constant record addresses using
unsigned lexicographic byte ordering and preserves the original record index.
Each tree node calls the comparator only once and reuses its signed result.

Packed literal string tables can be searched through non-consuming O0297 views.
The literal allocation and its common-exit release stay at their original
positions; each decision node substitutes a constant 1-based slice start.
Both three-way and equality-only view calls are recognized, with the latter
using the existing three-way ABI in the tree. The invariant key may have a
different length: comparison uses lexicographic bytes followed by length.
The literal handle must not escape or have any other users. Interned literal blobs use their
initializer byte length and explicit allocation length, not their typed element count.

When native target costs are available, small loops can be kept, dense or
collision-free word sets can use the existing switch selector, and remaining
ordered searches use a tree. The target model uses the same dense-table and
low-bit hash feasibility queries as the backend. Its thresholds are heuristics,
not measured cycle timings. The shared O0165 read-only proof rejects escaping
addresses, stores, device reads and opaque users.

The matcher also requires a single-entry loop region and rejects keys defined
inside the region. Those are correctness conditions for deleting the original
loop: no outside edge or surviving SSA use may point into blocks removed by the
rewrite.

## Applies to

```basic
DIM keys%(0 TO 99), i%, result%
DATA 3, 17, 42, 56, 91, ...        ' sorted constants
result% = -1
FOR i% = 0 TO 99
  IF keys%(i%) = k% THEN
    result% = i%
    EXIT FOR
  END IF
NEXT
```

when lowering produces the counted-search form, the table is materialized as
read-only constant data, and the result assignment has either become a promoted
phi or a direct return.

## Requirements for extended recognition

- **Must:** preserve the actual matching counter value and failure path for a constant, non-wrapping progression (including a nonzero start, positive stride and descending traversal). All visited indices must lie within the initialized table. An unvisited element must never become a hit.
- **Must:** prove that all deleted instructions have no surviving uses except the rewritten result phi, and that no other control-flow exit or table mutation is possible.
- **Should:** accept unsigned ordered loop predicates when the start, bound, every visited counter and the terminating counter remain nonnegative and exactly representable in the signed storage width. If the progression crosses the sign bit or wraps, keep the loop. Other counted-loop consumers retain their existing contract.
- **Should:** accept element-indexed and scaled byte-addressed tables, including a losslessly widened counter. Reuse the counted-loop progression proof and shared integer type ranges to prove exact offsets. Share global read-only use traversal with O0165; address escape, device reads, writes and opaque assembly/error-handler users must prevent recognition.
- **Should:** recognize fixed-width raw record searches using the existing non-consuming `rt_mem_compare` contract. The initialized byte buffer must be a whole number of records; the index is multiplied by the record width without wrapping. The visited records must be strictly ordered by unsigned byte lexicographic comparison (ascending or descending); the key address must be loop invariant. Reuse the comparison result for the equality and ordering tests at each node.
- **Should:** when the native x86 target cost is known, retain the original loop below the target's search break-even, delegate dense or low-bit perfect-hash candidates to `IrSwitch`, and otherwise use a balanced tree for ordered keys. Use the existing dispatch feasibility rules, not a second hash algorithm. The fetch-bound tiers keep a higher threshold than cached/predicted tiers; the cost model is a conservative heuristic, not measured cycle counts. The target-neutral entry retains its historical behavior.
- **Could:** consider wider packed scalar keys when their representation and lowering are proven.
- **Should:** recognize fixed-width slices of a packed immutable literal string through the non-consuming `rt_str_compare_view` or `rt_str_compare_eq_view` ABI (O0297), using the three-way comparator in the tree. The literal is allocated once in the preheader and released at the existing common exit; all other uses of its handle are forbidden. The 1-based slice start must be exactly `1 + index * width` with in-bounds slices. The other view's handle, start and length must be loop invariant. Reorder comparisons only, never allocations or releases.
- **Won't:** infer string-handle ordering or ignore runtime ownership effects from a raw pointer comparison.

Given a sorted immutable table and a constant in-bounds progression, when SPEED recognition replaces the scan, then hits return the original index, misses retain the original failure value, and the replacement has no search loop (integer keys need no table load; raw records use bounded comparisons). Given an out-of-bounds or wrapping progression, a mutable table, or an externally used deleted value, the original CFG must be retained; only a complete zero-based scan of mutable word storage is instead handed to the O0073 runtime ARRAY SCAN.

Reference: [NIST DADS, binary search](https://xlinux.nist.gov/dads/HTML/binarySearch.html). The implementation extends the existing repository decision tree; no external implementation code is imported. Unsigned comparison semantics follow the [LLVM integer comparison reference](https://llvm.org/docs/LangRef.html#icmp-instruction).

## Still planned

- Arbitrary owned dynamic-string comparisons and mutable string arrays. The consuming comparator remains unchanged when ownership, allocation/error behavior, and immutable ordering cannot be proved. Non-consuming packed-literal view and raw fixed-record searches are implemented.
- Additional non-constant or full-range unsigned induction progressions and runtime-initialized tables not covered by the exact counted-loop proof.
- Corpus-wide execution/oracle parity across all dialects and both optimizer modes. The portable source search test compares raw output between modes and checks the result sequence against a linear oracle in every declared dialect; the constructed IR and emitted-native tests independently require actual recognition. No vintage-compiler differential fixture exists yet.
