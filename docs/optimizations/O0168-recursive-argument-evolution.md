# O0168 — Recursive argument evolution analysis

| | |
|---|---|
| **Status** | ⬜ Planned |
| **Stage** | Whole-program analysis |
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

## Today

`OptPureFold` interprets this call **only when `n%` is a literal**; with a
variable argument nothing is known about the recursion at all.

## Planned

`n%` is recognized as decreasing by 1 with a base case at 1, giving a depth bound
of `n%` and a range of `[1, n%]` for every activation — which lets the checks
inside the body be dropped and the recursion be converted to a loop.

## What it needs

- Matching the recursive call's arguments against the parameters of the current
  activation, which is a small pattern match once the call graph is available.
- A **termination** argument for the recurrence (monotone toward the base case),
  which is also the fact [O0161](O0161-function-summaries.md) wants to record.
- The wrap check, as everywhere: `n - 1` stops being monotone once it wraps.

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
