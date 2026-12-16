# O0104 — Branch probability inference and block placement

| | |
|---|---|
| **Status** | ✅ Implemented (static inference and SPEED trace placement) |
| **Stage** | SSA CFG analysis / x86-16 emitter |
| **Source** | `Ir/Analysis/IrBranchProbabilities.cs`, `Backend/MachineBlockPlacement.cs`, `Backend/InstructionSelector.cs` |
| **Verified by** | `BranchProbabilityPlacementTests` |
| **Gate** | Optimizer enabled, `$OPTIMIZE SPEED` |
| **Related** | [O0041](O0041-branch-layout.md), [O0094](O0094-branch-inversion.md), [O0105](O0105-hot-cold-splitting.md), [O0274](O0274-profile-guided-code-layout.md) |

## Specification

**Must:** Infer relative probabilities for distinct conditional CFG edges without
changing the IR. Prefer a natural-loop continuation over an exit, and prefer
ordinary continuation over a non-returning error/END arm, an early return,
or a branch that prints an explicit error diagnostic.
Unconditional edges are certain; ambiguous conditional edges are equiprobable.
A constant-bound loop comparison is covered by the natural-loop rule, independent
of comparison polarity. The weights (90/10 for loop continuation, 80/20 for early
return or a literal error diagnostic, 99/1 for non-returning paths) are estimates, not measured profile counts.

**Must:** Under the x86 SPEED objective only, place a preferred successor
immediately after its branch if it has not already been placed, then extend the
trace through unconditional edges and further preferred edges. Keep the entry
first, retain every block exactly once, and preserve instructions and successor
labels. The existing branch straightener removes the jump to the new neighbour
or inverts the condition so that the preferred edge falls through. Layout happens
after selection and phi copies, before branch straightening and assembly, so
ordinary assembler fixups and jump relaxation resolve the new distances.

**Must:** Leave disabled, SIZE and balanced selections unchanged. Decline
functions with opaque control flow (ON ERROR handlers, inline assembly, or
address-taken blocks), and machine layouts with implicit fall-through or
unmatched branch targets. Never move an error handler whose incoming transfers
are absent from the CFG. Tied probabilities are not evidence for a new layout.

**Should:** Preserve the original order of blocks not selected for a trace and
use the existing target cost model to express the SPEED tradeoff. This helps the
8086 prefetch queue as well as later instruction caches and predictors.

**Could:** Use measured edge counts in a subsequent layout decision
([O0274](O0274-profile-guided-code-layout.md)).

**Won't:** Relocate assembled byte ranges, guess from arbitrary PRINT text beyond the explicit error marker,
split sections, duplicate blocks, or alter control flow.

## Observable behaviour

- Given a loop with a conditional exit, when probabilities are inferred,
  then its continuing edge is more likely than its exiting edge.
- Given a guard leading to an early return or explicit non-returning error arm,
  when optimized for speed, then the ordinary continuation falls through
  and the cold arm follows the hot trace.
- Given equally likely arms, an opaque transfer, or a non-SPEED selection,
  when selected, then this pass leaves the original layout unchanged.
- Given either branch polarity, when a preferred successor is placed next,
  then the same original condition still selects the same successor.

## Example

```basic
SUB Work(BYVAL n%)
  IF n% < 0 THEN
    PRINT "bad argument"
    EXIT SUB
  END IF
  PRINT n%
END SUB
```

A structured IF arm that returns while the other arm is the IF continuation is
an early-exit hint even when the continuation itself eventually returns. A general PRINT alone is not evidence that a path is cold. For the explicit
error-arm heuristic, a console print of a literal `error` or `error:` followed
by a message (case-insensitive) counts as a weak diagnostic hint. The literal
must be directly passed to `rt_print_str` with its exact byte length; unrelated
output, computed strings and file output are not classified. Non-returning and
loop evidence take precedence over diagnostic text.

## Reference

[LLVM BranchProbabilityInfo](https://llvm.org/docs/doxygen/classllvm_1_1BranchProbabilityInfo.html)
describes loop and cold-path heuristics. The implementation uses the repository's
own natural-loop analysis and machine branch cleanup, not upstream code or
probability constants.
