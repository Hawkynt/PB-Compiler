# O0117 — Bounds-check merging and hoisting

| | |
|---|---|
| **Status** | ✅ Implemented for the conservative SSA forms described below |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/BoundsCheckMotion.cs`, `IrMiddleEndPipeline.Standard` |
| **Gate** | `--optimize` |
| **Verified by** | `O0117BoundsCheckTests`, `IrPassManagerTests` |
| **Related** | [O0016](O0016-value-fact-analysis.md), [O0010](O0010-redundant-statement-elimination.md), [O0068](O0068-array-zero-fill-elision.md) |

## The idea

[O0016](O0016-value-fact-analysis.md) drops a bounds check that provably cannot
fire. When a check *can* fire it is observable behavior (Error 9) and may not be
dropped — but it may be:

- **merged**: several accesses with the same index in one statement need one
  check, not one per access;
- **hoisted**: a loop-invariant check moves to the preheader;
- **widened**: a counted loop over `lo TO hi` can check the two endpoints once
  before the loop instead of every index inside it.

The rule that makes all three legal: the check must still fire, with the same
error, on exactly the same inputs — only *sooner*, and only where nothing
observable happens in between.

## Applies to

```basic
$ERROR BOUNDS ON
DIM a%(0 TO 99), b%(0 TO 99), i%, n%
FOR i% = 0 TO n%             ' n% is not a constant, so O0016 cannot drop the checks
  a%(i%) = b%(i%) + b%(i%)
NEXT
```

## Before optimization

Three checks per iteration — one per subscript occurrence.

## Endpoint widening (when legal)

```asm
    ; preheader: check the endpoints once
    cmp     word ptr [n], 0063h
    jg      rt_err_arr
Top:
    ...                      ; no per-access checks at all
```

The illustrative assignment above may retain its per-iteration guard when
its stores or other effects cannot be proven unobservable; an unknown inclusive
limit can also wrap. Equivalent dominated guards may still merge in that case.

## Legality requirements

- A **dominance** argument for merging (the second check is dominated by the
  first with no write to the index in between) — the same invalidation set the
  CSE cache uses.
- For the loop form, the check must be *equivalent*: checking `hi` covers every
  index only when the sequence is monotonic and the lower endpoint is checked
  too. A `STEP` that can wrap breaks the equivalence.
- No observable statement may sit between the moved check and its original
  position, or the error would be raised at a different point in the output.

## Implementation contract (SSA)

**Must** preserve Error 9, normal results, zero-trip behavior and the order of
observable operations. The optimizing middle end may remove a repeated check
only when the same SSA operands and bounds have already passed on every
incoming execution. No inference is made from the name of an array or index.
A changed index or descriptor, alternate entry, error handler or inline assembly
must not invalidate this proof.

**Must** hoist a loop-invariant Error 9 guard only when the first execution
would reach it before any observable or potentially trapping instruction.
A guard in the first body block of a pretested loop needs the initial entry
predicate in the preheader; a zero-trip loop must not raise.

**Must** widen a unit-step, monotonic, non-wrapping counted loop guard to
its first and last indices only when all intervening operations are proven
effect-free and the guard cannot be skipped by an early exit. Otherwise keep
the original guard. In particular, output, unknown calls, observable stores,
other errors and potentially wrapping steps block widening.

**Could** extend the analysis to more complicated induction expressions or
prove private stores unobservable. **Won't** speculate a potentially failing
check across a source-visible effect or alter unoptimized lowering.

### Observable scenarios

- Given equal bounds and the same index on a straight-line path, when
  optimized, then only the first Error 9 guard survives.
- Given a different SSA index or a bypass of the first guard, when optimized,
  then the second guard remains.
- Given an invariant guard at loop entry, when optimized, then the preheader
  checks it only if the loop would execute; a zero-trip loop does not raise.
- Given an observable operation before the guard, when optimized, then the
  guard stays in place.
- Given a wrap-free counted loop with no intervening effects, when optimized,
  then checking both endpoints is equivalent to checking each iteration.

### References

LLVM's [LICM](https://llvm.org/docs/Passes.html#licm-loop-invariant-code-motion)
and [loop predication](https://www.llvm.org/docs/doxygen/LoopPredication_8cpp_source.html)
describe must-execute reasoning and range widening. The latter uses deoptimization
rather than BASIC's observable terminal error, so its speculation rules do not
transfer directly. Independently implemented for PB's SSA and Error 9 semantics;
no external source code or dependencies are incorporated.
