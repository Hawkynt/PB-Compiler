# O0261 — Termination analysis

| | |
|---|---|
| **Status** | ✅ Implemented on the IR path |
| **Stage** | Analysis infrastructure |
| **Source** | `Ir/Analysis/IrTerminationAnalysis.cs`, `Ir/Passes/FunctionSummaries.cs` |
| **Verified by** | `TerminationAnalysisTests`, `FunctionSummariesTests` |
| **Related** | [O0161](O0161-function-summaries.md), [O0166](O0166-dead-call-result-elimination.md), [O0132](O0132-compile-time-loop-evaluation.md) |
| **Split from** | [O0161](O0161-function-summaries.md) |

## The idea

"Does this call always return?" is a precondition several transformations
quietly need. Removing a pure call whose result is unused
([O0166](O0166-dead-call-result-elimination.md)) is only sound if the call
**terminates** — otherwise the program's observable behavior (hanging) changes.
The same applies to sinking a call into a branch and to evaluating a loop at
compile time.

## Applies to

```basic
FUNCTION Spin%(BYVAL n%)     ' pure, but may not terminate
  DO WHILE n% > 0
    ' n% is never decremented
  LOOP
  Spin% = 0
END FUNCTION

DIM t%
t% = Spin%(1)                ' removing this call would change the program
```

## What it needs

- A simple, conservative proof: bounded loops with monotone counters terminate;
  recursion with a decreasing measure terminates
  ([O0168](O0168-recursive-argument-evolution.md)); everything else is "unknown",
  which blocks the transformations that need the fact.
- Storage in the per-procedure summary ([O0161](O0161-function-summaries.md)).

## Contract

- **Must:** keep termination independent of memory purity; a positive proof is required before
  discarding an unused direct call. Unknown is not a proof of divergence.
- **Must:** prove acyclic returning control flow and canonical finite counted loops using the
  existing scalar-evolution facts. Reject residual cycles, opaque control flow, and unknown calls.
- **Must:** accept direct self-recursion guarded at entry by a positive integer measure, with
  every recursive call decreasing that same measure by one without wraparound. Reject mutual
  recursion and unrecognized recurrences.
- **Should:** propagate proven termination from callees to callers without optimistic assumptions
  about recursive cycles.
- **Could:** extend the ranking domain to symbolic bounds and more general recursion later.
- **Won't:** assume source programs make progress, or introduce a new optimizer pass.

Given a pure function with an unbounded CFG cycle or unguarded recursive call, when its unused
result is eliminated, then the call must remain. Given a returning acyclic body, a finite
canonical counted loop, or a guarded decreasing recursive body, when all other operations are
known to return, then the summary proves termination. Effectful or trapping calls remain
non-discardable regardless of control-flow proof.

The proof is independent of dialect. It uses the repository's fixed-width scalar evolution,
not mathematical unbounded counters. Reference concepts: [LLVM ScalarEvolution](
https://llvm.org/doxygen/classllvm_1_1ScalarEvolution.html) and [LLVM willreturn](
https://llvm.org/docs/LangRef.html#function-attributes); no upstream code is reused.
