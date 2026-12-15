# O0335 — Perfect-hash generation for static key sets

| | |
|---|---|
| **Status** | 🟡 Partial — verified integer and literal-string hashes, scalar record fields, and forwarding paths; broader shapes remain unverified |
| **Stage** | Mid-end + target dispatch |
| **Source** | `Ir/Passes/StaticSearchRecognition.cs`, `Ir/Passes/DataPerfectHash.cs`, `Ir/Passes/StringPerfectHash.cs`, existing `IrSwitch` target dispatch |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Verified by** | `StaticDispatchOptimizationTests`, `PerfectHashStaticSearchTests`, `StringPerfectHashTests`, `PerfectHashDifferentialTests`, `tests/diff/O0335.BAS` |
| **Related** | [O0100](O0100-perfect-hash-dispatch.md), [O0334](O0334-binary-search-recognition.md), [O0336](O0336-fsm-compilation.md) |

## The idea

A fixed set of keys admits a compact compile-time dispatch strategy. Where
[O0100](O0100-perfect-hash-dispatch.md) applies this to control flow, this entry
starts from a data-search loop and canonicalizes it into the same dispatch form.

## Implemented v1

For a canonical counted search over a unique read-only 8/16-bit integer table,
`StaticSearchRecognition` replaces the loop with an `IrSwitch` when the data is
not a sorted binary-search candidate. Each case returns the original table
index; the original failure block remains the mandatory default verification
path.

Byte searches are widened to a 16-bit switch subject before dispatch formation:
unsigned tables zero-extend the raw key pattern and signed tables sign-extend it.
This is semantically required because equality originally compared only the byte
pattern while the table's signedness defines the recovered case value, and it
also bridges byte searches to the x86 selector, whose optimized switch dispatch
operates on word/dword subjects. Without this bridge an 8-bit O0335 search became
an `IrSwitch` but could never reach the perfect-hash selector.

The existing target switch lowering is then free to choose its current
perfect-hash implementation, jump table, mask or decision tree according to the
set and target. No gperf code or generated implementation was copied.

## Applies to

```basic
DATA 17, 2, 91, 4, 33
FOR i% = 0 TO 4
  IF keys?(i%) = key?? THEN EXIT FOR
NEXT
```

when the table is a unique constant integer set and the loop has no other side
effects.

## Data hash (v2) contract

**Must:** For an otherwise recognized unordered integer search, consider a
bounded collision-free bit-window hash independently of switch lowering. For
8–256 keys, search contiguous windows of up to eight bits, smallest table first;
use at most twice as many slots as keys. Keep the existing switch for small
sets already served by a compact low-bit hash. Each slot contains the original
index (empty slots contain zero). Load the candidate from the original table
and compare the complete key before returning the candidate index. A mismatch
takes the original failure path, including any result phi. No unverified index
may escape. The generated index table must have a unique symbol.

**Must:** In SPEED mode, consult the existing target cost model for the
independent integer data-hash plan. Compare a conservative half-table scan
estimate with a mask, any shift, two dependent indexed loads and verification.
Model an 8086 multi-bit shift as a per-bit cost and later barrel shifters as
constant cost. Keep the existing switch when it already handles a small
low-bit set or when the independent hash does not pay for itself. This is a
representative profitability heuristic, not a measured benchmark.

**Should:** Support both signed and unsigned 8/16-bit keys and original
16-bit index results; retain a verified switch or binary search when the
bounded search fails or the result representation is unsupported.

**Must:** Accept a matching scalar record field read from a parallel read-only
constant integer table of the same count, indexed by the same counter. Return
or merge the payload rather than the index, and only read the payload after
full-key verification. The existing switch and binary fallback may materialize
constant field values. Decline mismatched lengths and mutable payloads for this constant-field fold.
For a hit block that computes a strided record address, retain the original
block, supply a verified index through a phi, and execute its original record
loads and other operations only on a hit. Accept a single-entry continuation of one or more blocks ending in a return
or a branch to the common exit. Preserve the continuation CFG and its internal
phis. Where the common exit has phis, preserve hit inputs and reproduce the
original header's failure inputs on the new failure edge. Decline dependencies
on other removed loop values, extra entries or address-taken removed blocks.

**Must:** Recognize a chain of at least four equality comparisons against
distinct non-empty string literals, all reading the same dominating borrowed
handle (or reloading the same ordinary pointer-valued local/global cell)
through private `rt_str_dup` calls. Keep the first block's evaluation prefix
in place; only its comparison suffix may move into a verification block. Try a collision-free compact bit
window of the literal lengths first, then of a single byte position
(up to the first 32 bytes of the longest key). A position past the end of a
literal contributes zero, matching the runtime character read; a zero byte or
short input still requires full membership verification. If neither works,
combine length with one of the first eight positions, or (for eight or more
keys) combine two of those positions. Try XOR with the second feature shifted left by 1–7 bits, using a
16-bit intermediate and the same compact-window budget. Prefer single-feature
plans; the bounded two-feature search never adds an unbounded compiler cost.
Dispatch on the same runtime features and bit window. Keep the candidate's original consuming comparison and route
every failed verification to the original default. Do not change chains with
other effects after the first comparison starts, shared intermediate
comparison blocks or default phis. No new runtime ABI
is needed: use the existing borrowed length and consuming character read.

Given a chain of distinct keywords with a separating character, when optimized,
then a matching input reaches its original arm, a non-member sharing that
character still fails its full comparison, and an unmapped hash goes to the
default. Given keys `a`, `aa`, `ab`, `ac`, when optimized, then the second
byte (zero for `a`) separates the members; a colliding short input such as
`b` still reaches the default. Given a set requiring two character positions, use their verified combined
hash when the set is large enough to justify two reads. Given duplicate
discriminators without another compact window, leave the original chain intact.

**Should:** Accept unconditional forwarding blocks between the loop header,
comparison and latch; reject conditional bypasses and extra return paths.

**Won't:** Introduce runtime dependencies or copy external generator code.

Given a static set whose low bits collide but a higher bit window separates
its members, when the search is optimized, then each original member returns
its original index, and every non-member (including hash collisions and empty
slots) takes the original failure path. Given a set without a compact window,
the existing dispatch remains available.

Reference: [GNU gperf description](https://ftp.gnu.org/old-gnu/Manuals/gperf-2.7/html_node/gperf_5.html)
for the static dictionary and membership-verification principle only; the
bit-window search and IR construction are original, with no external code
or dependency reused.

## Oracle acceptance

The shared `tests/diff/O0335.BAS` probe exercises keyword membership,
non-member collisions, short keys and integer record-index lookup. The
existing vintage differential harness runs it against every configured
dialect oracle, then compares both SPEED-enabled and explicitly unoptimized
executables with the same oracle output. The interpreter variant ends with
`SYSTEM` to return to DOS. Only the probe opts into this additional run; the
other differential fixtures keep their original compiler settings.
The ordinary CRLF normalization of the harness remains unchanged.

## Still planned

- Dynamic string-array searches and literal sets with no compact bounded feature hash.
- Record continuations with external entries or carrying unrelated loop values.
- Measured target-specific cycle calibration beyond the representative cost model.
- More general verification/fallback shapes and non-canonical search loops.
