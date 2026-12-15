# O0228 — Arithmetic-series folding

| | |
|---|---|
| **Status** | ✅ Implemented — signed 16-bit constant-trip series |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/RecurrenceClosedForm.cs`, `CountedLoop.cs`, `IrMiddleEndPipeline.cs` and `DeadLoopElimination.cs` |
| **Tests** | `RecurrenceClosedFormTests`, `DeadLoopEliminationTests`, `BackendDialectDifferentialTests`, `tests/diff/DIFF139.BAS` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Split from** | [O0020](O0020-idiom-replacement.md) |

## What it is

A constant-trip loop whose body accumulates the counter (`s = s + i`) computes a
closed-form total. The loop is replaced by a single add of the folded sum.

The IR implementation extends `RecurrenceClosedForm` rather than introducing
another loop matcher. The syntax-level version (`TryEmitForIdiom`) was retired
with the direct emitter.

## Sample

```basic
$OPTIMIZE SPEED
DIM i%, s%
FOR i% = 1 TO 100
  s% = s% + i%
NEXT
```

## Without / with

```asm
    ; without: 100 iterations

    mov     ax, [s]          ; with
    add     ax, 13BAh        ; 5050, folded at compile time
    mov     [s], ax
    mov     word ptr [i], 0065h
```

## Equivalent BASIC

```basic
s% = s% + 5050
i% = 101
```

## Why it is safe

The total is computed by **simulating the exact iterates** (signed compare,
16-bit wrap on increment), not by the textbook `n(n+1)/2` formula — so the
wrap behavior of the accumulated value is reproduced rather than assumed. An
`$ERROR NUMERIC` overflow still raises exactly where the looped original would.

## Requirements (MoSCoW)

- **Must:** under SPEED, recognize a signed 16-bit SSA accumulator adding the
  same-width counted-loop induction phi, in either operand order, when its
  intermediate values are not observed and the loop runs its full count.
- **Must:** simulate the exact counter values with the existing counted-loop
  truncation semantics; replace the final accumulator by its initial value
  plus the modular sum, and preserve the final counter value if observed.
- **Must:** retain trapping or observable work, and decline early exits,
  unknown/nonterminating trip counts, float or mixed-width accumulators,
  hidden control flow and intermediate accumulator observations.
- **Should:** let the existing dead-loop pass remove the now-unused loop.
- **Could:** extend to other integer widths after their semantics are verified.
- **Won't:** derive a symbolic formula for runtime bounds in this change.

## Observable behavior

- Given a finite constant-trip integer loop, when SPEED folding runs, then
  the final accumulator and counter agree with the original loop and an
  otherwise effect-free loop disappears.
- Given a descending/non-unit step or a wrapping accumulator, when folding
  runs, then its result equals the exact sequence of width-truncated additions.
- Given a runtime initial accumulator, when folding runs, then the final value
  is one addition of the precomputed total to that initial value.
- Given a running total that is read, an early exit, an unknown bound or
  explicit trapping arithmetic, when optimization runs, then the original
  observable work and error behavior are preserved.
- Given a non-SPEED objective, when optimization runs, then this series
  transformation is disabled (the existing constant-step recurrence is unchanged).

## Limits

Variable bounds need the symbolic closed form and its overflow proof —
[O0134](O0134-recurrence-shortening.md).
