# O0020 — Algorithmic idiom replacement

| | |
|---|---|
| **Status** | ✅ Implemented — inline scalar `SWAP`, deletion of finite unobservable computation loops, and exact counter exit values; source-empty waits survive |
| **Stage** | IR lowering and middle end (loop passes); x86 back end (peephole) for `SWAP` |
| **Source** | `Ir/Passes/DeadLoopElimination.cs`, `Ir/Passes/RecurrenceClosedForm.cs` (empty loop); `Ir/IrLowering.cs` — `LowerSwap`, `Backend/Peephole.cs` — `FoldSwaps` (`SWAP`) |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` (loop deletion); scalar `SWAP` lowering is independent of the loop gate |
| **Tests** | `DeadLoopEliminationTests`, `AlgorithmicIdiomReplacementTests`, `RecurrenceClosedFormTests`, `Emit_GivenScalarSwap_WhenPb36_ThenInlineXchgNotRuntimeCall`, `tests/diff/O0020.BAS` via `scripts/run-diff-tests.sh` |
| **Related** | [O0007](O0007-loop-unrolling.md), [O0025](O0025-pure-function-folding.md), [O0073](O0073-algorithmic-idiom-catalog.md) |
| **Split into** | [O0227](O0227-constant-fill-stosw.md), [O0228](O0228-series-folding.md), [O0229](O0229-copy-loop-movsw.md) |

## What it is

Instead of optimizing a loop instruction by instruction, the compiler recognizes
what the **whole loop computes** and substitutes a better algorithm — but only
where the result is provably bit-identical.

**This page covers optimizer-emptied computation loops**: counted loops whose bodies compute nothing
anyone reads. `DeadLoopElimination` deletes it under `$OPTIMIZE SPEED` when its
trip count is a known finite number, every body instruction is discardable, and
nothing the loop defines except its provably constant final counter is read after it. An
accumulator that only adds a constant is first replaced after the loop by its
closed form `start + step * trips` (`RecurrenceClosedForm`), which is what
empties such a loop. For a same-width integer counter with constant start and step, the exit value is
`start + step * trips` modulo its width. Only external uses of the header counter
are replaced, and only as part of a successful deletion. The other recognized shapes — constant
fill, arithmetic series, array copy — each have their own entry (see *Split
into* above).

A loop empty in the source is tagged before optimization and is not deleted or
unrolled. Its timing intent is retained through AST, HIR and IR; empty optimized
IR alone is not evidence that the author intended a delay.

**Inline `SWAP`** is a non-loop idiom in the same spirit: `LowerSwap` lowers
`SWAP a, b` of two scalars — INTEGER/LONG/BYTE, or a dynamic string's handle —
as two loads and two crossed stores, never the runtime `rt_swap` byte loop.
The commonest use is a sort inner loop. When the values are not otherwise
needed in registers, the back end's `Peephole.FoldSwaps` rewrites the four moves
as `mov r,[a]; xchg r,[b]; mov [a],r`. A string's handle changes owner exactly
once, so nothing is copied or freed. A whole UDT is swapped by three block
copies through a frame temporary. Verified by an `absent-call rt_swap` byte
assertion and `Emit_GivenScalarSwap_WhenPb36_ThenInlineXchgNotRuntimeCall`.

## Sample

```basic
$OPTIMIZE SPEED
DIM i%, t%
FOR i% = 1 TO 1000 : NEXT              ' intentional wait: retained
FOR i% = 1 TO 400 : t% = t% + 2 : NEXT ' closed recurrence
PRINT i%; t%
```

The second loop can be replaced by `i% = 401` and `t% = t% + 800` when
its integer recurrence is proven. The first loop still executes.

## Why it is safe

- A loop is deleted only with a known finite trip count, so a loop that never
  ends is never replaced by one that does.
- Every body instruction must be discardable under the central effect
  contract: a store, a possible trap (an `$ERROR` check, a division),
  a call with unknown effects or inline assembly keeps the loop.
- `$OPTIMIZE SPEED` gating is not a performance preference but a correctness
  courtesy: DOS-era code uses empty loops as **delay loops**, and under SPEED
  source-empty loops stay under SPEED as well as SIZE. Under
  `$OPTIMIZE SIZE` computation-loop deletion is disabled.
- The closed form is limited to INTEGER accumulators: two's-complement addition
  wraps the same whether it is repeated or multiplied, and float rounding does
  not.

- A finite outer counter alone is insufficient: a remaining internal cycle may
  never reach its latch. Reject a region with an internal cycle other than its
  counted back edge. Preserve other preheader edges and exit-phi incomings.

## Acceptance (MoSCoW / Given–When–Then)

- **Must:** Given a finite effect-free computation loop with only the header
  counter live out, when optimizing for SPEED, then replace that value with the
  exact exit constant and remove the loop. Include ascending, descending,
  non-unit and wrapping steps; reject unknown or nonterminating counts.
- **Must:** Given a source-empty wait, a surviving internal cycle, a trap,
  another live-out value or an early exit, when considering deletion, then
  retain the loop. SIZE and optimizer-off must not enable deletion.
- **Must:** Given an exit phi or a conditional preheader, when deleting a loop,
  then preserve the unaffected edge and incoming values and verify the IR.
- **Should:** Given portable BASIC, when compiled in both optimizer modes for
  every dialect, then executed output and exit status agree byte for byte.
  The portable file-output fixture also runs against each available genuine
  vintage oracle with optimizer-off and SPEED explicitly selected. Missing or
  unusable oracle toolchains retain the harness's existing skip reporting.
- **Could:** Extend recognition to additional independently proved loop shapes.
- **Won't:** Implement the separately tracked fill, series, copy or catalog
  idioms here.

Reference: [LLVM loop-deletion contract](https://llvm.org/docs/Passes.html#loop-deletion-delete-dead-loops)
(behavioral reference only; implementation uses the repository's own IR).

## Limits

MIN/MAX scans, bubble-sort shapes lowering to `ARRAY SORT`, and further whole
algorithm recognitions are [O0073](O0073-algorithmic-idiom-catalog.md).
