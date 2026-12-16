# O0168 — Recursive argument evolution analysis

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Whole-program analysis |
| **IR** | `Ir/Analysis/IrRecursiveArgumentEvolution.cs` — cached module analysis, consumed by `IrRangeAnalysis` and `RangeCheckElim`; verified by `RecursiveArgumentEvolutionTests` and `BackendDialectDifferentialTests.Run_GivenRecursiveArguments_ThenBothOptimizationModesProduceIdenticalOutput` |
| **Related** | [O0167](O0167-tail-call-fact-propagation.md), [O0110](O0110-general-induction-variables.md), [O0134](O0134-recurrence-shortening.md) |

## The idea

A recursive procedure's parameters usually follow a **recurrence**: `n - 1`,
`acc + n`, `ptr + stride`, `lo`/`mid+1` in a binary search. Recognizing the
evolution gives the same facts a loop's induction variables give:

- a **range** for the parameter across all recursive activations;
- a **depth bound**, which turns a recursion into a bounded loop and makes
  [O0132](O0132-compile-time-loop-evaluation.md) applicable;
- an **induction-variable** treatment for a pointer parameter, so array walks
  step rather than recompute ([O0110](O0110-general-induction-variables.md)).

## Applies to

```basic
FUNCTION Fact&(BYVAL n%)
  IF n% <= 1 THEN
    Fact& = 1
  ELSE
    Fact& = n% * Fact&(n% - 1)
  END IF
END FUNCTION
```

## Implementation

`IrModuleAnalyses.RecursiveArgumentEvolution` reuses the direct-call graph.
A recurrence is recorded only when every self-call agrees on the corresponding
parameter update. Dominating conditional edges supply the guard interval;
the mathematical step must fit the declared type on the entire guarded interval.

For the factorial above, the recursive edge has `n > 1` and step -1. For an
entry value of 5 there are at most four recursive edges, or five activations.
With visible literal entries in [1,5], all activations are confined to [1,5].
If a runtime caller can supply a value below 1, the initial activation is
included and the analysis does not assume positivity.

`IrRangeAnalysis` uses proven parameter intervals as SSA seeds, so the existing
comparison-folding and check-elision passes consume the same facts without a
second check-elimination mechanism. Tail calls continue to be lowered by the
existing tail-recursion pass; non-tail factorial still needs its frames.

### Limits

Integer recurrence shapes cover scalar widths through 64 bits; the mathematical
depth and range proofs are restricted to widths through 32 bits to keep interval
and depth arithmetic representable. Byte-offset GEP recurrence shapes are
reported without assuming pointer bounds or address no-wrap. Mutual recursion,
non-additive evolution, unknown steps, and guards that cannot establish a
non-wrapping direction do not yield a depth proof. The result is a bound on a
chain of direct recursive activations, not a proof of total function termination.

## Specification

**Must:** recognize direct self-call recurrences over SSA parameters (unchanged,
integer addition/subtraction by a constant or another parameter, byte-offset
pointer stepping). Every reachable self-call must agree before a parameter
receives a recurrence fact. These are structural, modular recurrences, not
promises that an addition cannot wrap.

**Must:** prove a bound on consecutive self-call edges when an integer
parameter has a nonzero constant step and every recursive edge is dominated
by a compatible integer guard. In mathematical space, the guard and step
must exclude wrap at the declared width. For a descending step of magnitude
`d` and recursive lower limit `L`, an entry value `x` contributes at most
`max(0, floor((x-L)/d)+1)` recursive edges (one more activation including
the entry); the ascending case is symmetric. Earlier exits are allowed.
Unknown incoming values use their type interval. When the call graph is
closed, literal incoming arguments supply a narrower initial interval.
Include the initial activation even when it is already in the base case.

**Should:** supply the resulting inductive integer ranges to the existing
range analysis, including additive accumulators when the depth and step
ranges prove that the entire evolution fits the type. Pointer steps describe
address evolution only; they do not prove object bounds or pointer no-wrap.

**Could:** extend the facts to mutual recursion and relational/binary-search
recurrences in a later analysis. **Won't:** infer total termination of a
procedure (it can loop, trap or call something else), rewrite non-tail
recursion, or assume a pointer remains in its allocation. The existing tail
recursion pass is responsible for frame reuse.

### Observable behavior

- Given a guarded countdown from 5 to 1, when analyzed, then the parameter
  range is [1,5] and the maximum number of recursive edges is 4.
- Given a runtime entry value, then the same bound can be evaluated for that
  value, and type-wide facts remain conservative.
- Given an accumulator and a pointer stepped on the same recursive edge,
  then their recurrence shapes are available; only proven integer ranges
  may be used for comparison folding.
- Given an unguarded decrement, a wrapping step, a mismatched guard, or
  conflicting recursive arguments, then no unsupported depth/range is inferred.
- Given a base-case entry below the threshold, then that initial value is
  included rather than incorrectly asserting the threshold as a lower bound.

Reference: Lee, Jones and Ben-Amram, *The Size-Change Principle for Program
Termination* (POPL 2001), and LLVM's
[ScalarEvolution interface](https://llvm.org/doxygen/classllvm_1_1ScalarEvolution.html)
(no-wrap and recurrence distinction). This analysis is an independent
implementation using the existing IR and interval domain; no external code
or dependencies are incorporated.
