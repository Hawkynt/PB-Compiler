# O0121 — Reduction tree balancing

| | |
|---|---|
| **Status** | ✅ Implemented (target-gated; execution validation pending) |
| **Stage** | Late native mid-end |
| **Source** | `Ir/Passes/ReductionTreeBalancing.cs`, `IrMiddleEndPipeline.RunNativeModule`, `CodeGen/TargetCost.cs` |
| **Tests** | `ReductionTreeBalancingTests`, `ReductionTreeDialectTests` |
| **Gate** | Optimizer on, SPEED, Pentium or later |
| **Related** | [O0061](O0061-reassociation.md), [O0119](O0119-reduction-recognition.md), [O0120](O0120-multiple-accumulators.md) |

## The idea

`a + b + c + d + e + f + g + h` parses left-associatively into a chain seven
operations deep. Reassociated into a balanced tree it is three levels deep, and
on any target that can issue two independent operations at once the difference
is real.

```
((((((a+b)+c)+d)+e)+f)+g)+h      ->      ((a+b)+(c+d)) + ((e+f)+(g+h))
```

## Applies to

```basic
$CPU 80586
$OPTIMIZE SPEED
DIM a%, b%, c%, d%, e%, f%, g%, h%, t%
t% = a% + b% + c% + d% + e% + f% + g% + h%
```

## Before

A strictly serial chain of seven adds through the accumulator.

## After

Four independent adds, then two, then one — same value, three of the original seven levels of
dependency depth.

## Legality and profitability

- [O0061](O0061-reassociation.md)'s legality argument, which is the binding
  constraint: reassociation of integer `+`/`*` is exact modulo 2ⁿ, but it changes
  **which intermediate overflows first**, so it is off under `$ERROR OVERFLOW`
  and needs the per-node type check every other fold uses.
- Enough registers to hold the partial results
  ([O0058](O0058-386-register-allocation.md)); with one accumulator the balanced
  tree spills and loses.
- Never for floats — floating-point addition is not associative, and PB's
  observable output would change.

## Acceptance contract

- **Must:** for an unchecked, same-type integer add or multiply tree of four
  to sixteen leaves, on a Pentium-or-later native SPEED target, reduce the
  operator dependency depth to at most ceil(log2(n)) whenever that is an
  improvement. Preserve leaf order, all leaf evaluations, and the number of
  operations. An eight-leaf chain goes from seven to three levels.
- **Must:** do not absorb shared nodes, cross basic-block or promotion
  boundaries, reassociate floats, or transform functions with observable
  error handling, explicit runtime error paths or inline assembly.
- **Must:** leave optimizer-off, SIZE, neutral and pre-Pentium targets alone.
  Run after the ordinary canonicalization/fixed-point pipeline, not inside it.
- **Should:** keep the register demand bounded by the small tree limit and
  schedule partial results as soon as their operands are available within the
  original chain; the allocator retains responsibility for spilling.
- **Could:** extend the target cost model to other back ends when measured.
- **Won't:** split loop-carried accumulators or implement floating-point fast
  math here.

Given a serial eight-leaf chain, when the eligible late pass runs, then the
result has seven operations and depth three, with the same leaf sequence and
wrapping value. Given an already minimal-depth tree, a shared intermediate,
a checked or floating-point chain, or an ineligible target, when the pass
runs, then it does not dissolve the protected computation. Given the pass
runs twice, then the second invocation makes no change.

The algebraic basis is fixed-width modular arithmetic (see the
[LLVM language reference, add/mul](https://llvm.org/docs/LangRef.html#add-instruction));
the implementation is independent and uses this repository's SSA use lists.
