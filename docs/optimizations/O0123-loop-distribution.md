# O0123 — Loop distribution and fission

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | [`LoopDistribution`](../../PowerBasic.Compiler/Ir/Passes/LoopDistribution.cs) |
| **Tests** | [`LoopDistributionTests`](../../PowerBasic.Compiler.Tests/Ir/LoopDistributionTests.cs), [`IrPassObservableEquivalenceTests`](../../PowerBasic.Compiler.Tests/Emit/IrPassObservableEquivalenceTests.cs), [`BackendDialectDifferentialTests`](../../PowerBasic.Compiler.Tests/Backend/BackendDialectDifferentialTests.cs), [`LOOPDIST.BAS`](../../tests/diff/LOOPDIST.BAS) |
| **Stage** | Mid-end |
| **Related** | [O0062](O0062-loop-restructuring.md) (fusion — the inverse), [O0026](O0026-auto-vectorization.md), [O0172](O0172-loop-dependence-analysis.md) |

## The idea

Splitting one loop into several is the inverse of fusion, and it pays for two
different reasons:

1. **Enabling vectorization** — a loop that mixes a vectorizable elementwise
   computation with something that is not (a call, a dependence-carrying update)
   vectorizes neither. Split apart, the clean half becomes eligible.
2. **Reducing register pressure** — a body with more live values than registers
   spills on every iteration; two smaller bodies may each fit.

## Applies to

```basic
DIM i%, a%(0 TO 999), b%(0 TO 999), c%(0 TO 999)
FOR i% = 0 TO 999
  c%(i%) = a%(i%) + b%(i%)      ' vectorizable
  CALL Log(c%(i%))              ' not
NEXT
```

## Original motivating example

An unknown call still prevents distribution: its effects cannot be proven independent.
With a sufficient effect contract, the desired shape would be:

```basic
FOR i% = 0 TO 999 : c%(i%) = a%(i%) + b%(i%) : NEXT     ' now vectorizable
FOR i% = 0 TO 999 : CALL Log(c%(i%)) : NEXT
```

## Legality and cost requirements

- **Dependence analysis** ([O0172](O0172-loop-dependence-analysis.md)):
  distribution is legal only if no dependence cycle spans the two halves, and
  only if reordering the *observable* effects is unobservable — a `PRINT` in one
  half and a computation in the other may not be separated if the computation
  can trap.
- Register-pressure estimation to decide the fission case
  ([O0176](O0176-register-pressure-scheduling.md)).
- The counter's post-loop value must come out the same, which is automatic when
  both loops keep the original bounds.

## Implementation contract

- **Must:** preserve execution order of every RAW, WAR and WAW dependence; only
  distribute when O0172 reports complete memory facts and no dependence points
  from the second partition back into the first. Packed vectorization must also
  reject shifted overlapping lanes in a partition containing a recurrence. Preserve the final counter and
  exit phi edges. Require a single-entry, straight-line, constant-trip integer
  loop with a counter-only header and no additional loop-carried SSA state.
- **Must:** reject unknown calls, observable I/O, device memory, traps, additional
  entries/exits, and unknown pointer provenance or unproven fixed-object bounds. In particular the illustrative
  `Log` call above is not legal without a sufficiently precise effect contract.
- **Should:** split two or more stores when a resulting partition has the
  two-load, word-operation shape useful to the packed vectorizer, or when
  peak live body SSA values decrease from at least five. Require at least
  eight iterations; production runs this size-growing pass only under the speed objective.
- **Could:** duplicate shared deterministic, effect-free address/arithmetic
  instructions; never duplicate loads or other effects.
- **Won't:** speculate through opaque effects, expand scalar recurrences into
  temporary arrays, or insert runtime alias checks in this implementation.

### Observable scenarios

Given independent stores in one qualifying loop, when distribution runs,
then two consecutive loops carry the same counter progression and store the
same values. Given a backward cross-partition dependence, an opaque call, a
potential trap, or an unprofitable loop, when distribution runs, then the
original loop remains. Given an exit phi or post-loop counter use, when
distribution runs, then its incoming edge and value remain correct.

Reference: [LLVM loop distribution metadata](https://llvm.org/docs/TransformMetadata.html)
and [Clang loop distribution](https://releases.llvm.org/19.1.0/tools/clang/docs/LanguageExtensions.html).
These document the transformation, not a source-code port; the implementation
uses the existing IR dependence analysis and cloning primitives.
