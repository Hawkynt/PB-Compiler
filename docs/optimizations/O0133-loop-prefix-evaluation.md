# O0133 — Loop prefix evaluation

| | |
|---|---|
| **Status** | ✅ Implemented — guarded SSA prefix snapshots |
| **Stage** | Mid-end |
| **IR** | `LoopUnroll.RunPrefixEvaluation`, scheduled by `IrMiddleEndPipeline`; verified by `LoopPrefixEvaluationTests` and `IrPassObservableEquivalenceTests` |
| **Related** | [O0132](O0132-compile-time-loop-evaluation.md), [O0115](O0115-loop-peeling.md), [O0025](O0025-pure-function-folding.md) |

## The idea

A loop that cannot be fully evaluated at compile time — because a later
iteration reads something unknown — can often have its **first N iterations**
evaluated anyway. The compiler emits the resulting state and starts the runtime
loop from iteration N.

It is loop peeling ([O0115](O0115-loop-peeling.md)) where the peeled iterations
are not merely simplified but **executed**.

## Applies to

```basic
DIM i%, acc&, n%
acc& = 1
FOR i% = 1 TO n%             ' n% is unknown...
  acc& = acc& * i%
NEXT
```

## Before

Every iteration runs, including the first few whose values are fully determined.

## Equivalent BASIC

```basic
' iterations 1..4 evaluated at compile time
IF n% <= 4 THEN
  acc& = <the exact value for n%>   ' a small table or a switch
ELSE
  acc& = 24                          ' state after i% = 4
  FOR i% = 5 TO n%
    acc& = acc& * i%
  NEXT
END IF
```

## What it needs

- The evaluator from [O0025](O0025-pure-function-folding.md) plus a **state
  snapshot** mechanism: what the peeled prefix leaves in each variable.
- A guard for the case where the real trip count is **shorter** than the
  evaluated prefix — that is what the `IF n% <= 4` branch above is for, and
  getting it wrong changes the program's output.
- A budget, since the prefix is unrolled code plus data.

## SSA implementation contract

- **Must:** for a canonical single-entry, straight-line integer FOR loop with a
  runtime-invariant bound and constant initial SSA state, evaluate up to four
  complete iterations using `IrConstFold`. Each snapshot contains every header
  phi, including the counter. Select the snapshot for the number of iterations
  actually reached (including zero), then enter the unchanged residual loop.
- **Must:** retain the original comparison predicate, integer width and all
  post-loop uses. Decline side effects, unknown initial state, unsupported or
  potentially trapping instructions, hidden control flow and empty wait loops.
  Stop at the first iteration that cannot be evaluated; do not commit a partial
  iteration. Require a non-counter recurrence and at least two snapshots beyond
  the initial state to justify dispatch.
- **Should:** bound compile time and generated code: at most four iterations,
  eight phis and 32 body instructions; only specialize speed-oriented builds.
- **Could:** extend the evaluator to more pure operations and branched bodies.
- **Won't:** speculate through calls, memory accesses or exception checks.

Given a runtime bound, when the optimizer evaluates a four-iteration prefix,
then bounds permitting zero through four iterations select the corresponding
exact state, and larger bounds continue from the fourth state. Given an
unsupported operation, when no profitable safe prefix exists, then leave the
original CFG and its use-lists untouched. Given a wrapping counter, when the
prefix is evaluated, then each original comparison is respected in order.

Reference: [LLVM loop peeling](https://llvm.org/docs/LoopFusion.html#loop-peeling-optional)
describes the general separation of a prefix and residual loop. The SSA snapshot
evaluator is original code using this repository's constant folder and loop matcher;
no LLVM implementation code is reused.
