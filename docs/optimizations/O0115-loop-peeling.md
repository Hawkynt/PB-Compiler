# O0115 — Loop peeling

| | |
|---|---|
| **Status** | ✅ Implemented — `LoopPeeling` in `IrMiddleEndPipeline.Standard` |
| **Stage** | Mid-end |
| **IR** | `Ir/Passes/LoopPeeling.cs` — shared loop and scalar-evolution facts prove a first-only signed integer comparison; `IrCloner` copies the first body and transfers all latch values to the residual header. Verification: `LoopPeelingTests`, `IrPassObservableEquivalenceTests` and `tests/diff/LOOPPEEL.BAS` (both optimizer modes against available dialect oracles). |
| **Related** | [O0007](O0007-loop-unrolling.md), [O0114](O0114-loop-unswitching.md), [O0139](O0139-alignment-versioning.md) |

## The idea

Some loop bodies contain a branch that is only ever taken on the **first**
iteration — an initialization test, a "previous value" guard, a first-element
special case. Peeling that iteration out of the loop lets the branch be resolved
at compile time in both copies: taken in the peeled prologue, provably not taken
in the remaining loop.

## Applies to

```basic
DIM i%, prev%, a%(0 TO 99), d%(0 TO 99)
FOR i% = 0 TO 99
  IF i% = 0 THEN
    d%(i%) = 0                  ' only on the first iteration
  ELSE
    d%(i%) = a%(i%) - a%(i% - 1)
  END IF
NEXT
```

## Before peeling

100 tests of `i% = 0` for one true outcome, and a branchy body that blocks the
loop passes that want straight-line code.

## After peeling

```basic
d%(0) = 0                       ' peeled
FOR i% = 1 TO 99
  d%(i%) = a%(i%) - a%(i% - 1)  ' branch-free
NEXT
```

## Proof obligations

- A first-iteration value analysis: the condition must be decidable for `i =
  lower bound` and provably false for every later value — which is
  [O0016](O0016-value-fact-analysis.md)'s counter range applied to the peeled
  and residual loops separately.
- The trip count must be provably ≥ 1 before peeling, or the peeled copy needs
  its own guard.
- It is also the enabling transform for **alignment peeling**
  ([O0139](O0139-alignment-versioning.md)), where the peeled iterations exist to
  bring a pointer to a vector boundary.

## Implementation contract

- **Must:** peel exactly one iteration of a canonical integer counted loop when
  scalar evolution proves at least one body entry and a counter comparison has
  one outcome at entry and the opposite outcome on every remaining iteration.
  Preserve the original loop test for the residual loop, the order of effects,
  every loop-carried SSA value, and the final counter value.
- **Must:** decline unknown or zero trip counts, wrapping compared recurrences, alternate
  entries/exits, hidden control flow, and regions whose header has work other
  than phis and the count test. No speculative execution.
- **Should:** bound duplication to 96 body instructions and simplify both
  branches using their proven outcomes, leaving ordinary CFG cleanup to remove
  unreachable arms. Reuse shared loop/scalar-evolution facts and IR cloning.
- **Could:** generalize the range proof to unsigned or more complex affine predicates.
- **Won't:** implement alignment peeling (O0139) or runtime trip-count guards here.

### Observable scenarios

- Given a nonempty ascending or descending counted loop with a first-only signed
  equality or relational comparison, when optimized, then the first arm executes once,
  the opposite arm executes for the remaining iterations, and printed output
  and live-out values equal the original.
- Given a singleton loop, when peeled, then the residual header immediately
  exits and the first arm executes exactly once.
- Given a zero-trip loop, a dynamic bound, or a comparison which changes later
  than the first iteration, when considered, then the pass leaves it untouched.
- Given an additional entry, exit, nested loop or opaque control flow, when
  considered, then the pass declines rather than guessing.

Reference: [LLVM loop terminology](https://llvm.org/docs/LoopTerminology.html)
for canonical preheaders and header/body distinction; independent implementation
using this repository's SSA primitives, no external code incorporated.
