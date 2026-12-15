# O0167 — Tail-call fact propagation and specialized tail loops

| | |
|---|---|
| **Status** | ✅ Implemented — self tail loops in the common SSA middle end |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/TailRecursion.cs`, `Ir/Passes/IrMiddleEndPipeline.cs`, `Ir/Analysis/IrKnownBitsAnalysis.cs`, `Ir/Analysis/IrAlignmentAnalysis.cs`; existing `IrRangeAnalysis`, `IrScalarEvolution` and `IpConstantProp` |
| **Gate** | `--optimize` |
| **Verified by** | `TailLoopFactTests`, `BackendTailRecursionTests`, `tests/diff/DIFF29.BAS` (oracle execution required) |
| **Related** | [O0014](O0014-tail-call-optimization.md), [O0016](O0016-value-fact-analysis.md), [O0110](O0110-general-induction-variables.md) |

## Requirements

- Must: expose eligible self tail calls as natural SSA loops after promotion,
  before the ordinary loop and scalar optimizers, retaining late discovery
  of calls exposed by other transformations.
- Must: preserve the first activation's actual argument and each tail edge's
  argument independently. An unchanged parameter is loop invariant; a proven
  singleton integer argument on a tail edge may be materialized as a constant.
  Unknown or conflicting facts must never be treated as constants.
- Must: join ranges, known bits and pointer alignment conservatively across
  the incoming values, including the initial activation. A guard on a single
  tail edge is not a guard on the entire loop.
- Must: preserve the O0014 eligibility restrictions, argument evaluation,
  wrapping arithmetic, observable effects and unoptimized behavior.
- Should: reuse the existing natural-loop, scalar-evolution, range, constant,
  known-bit and memory optimizers, rather than duplicate their logic.
- Could: specialize an entry using whole-program facts already proven by
  interprocedural constant propagation.
- Won't: infer unproven termination, clone arbitrary recursive procedures,
  or extend O0014 to new calling conventions (O0168 covers general recursion).

## Observable behavior

- Given a self tail call whose integer argument is constrained to one value
  by a dominating guard, when lowered to a loop, then that edge carries the
  constant and the initial argument is still represented separately.
- Given a parameter forwarded unchanged on every tail edge, when lowered,
  then its users read the original invariant argument.
- Given a guarded counted tail loop, when the normal optimizing pipeline
  runs, then the natural-loop and range analyses see its recurrence and
  remove only checks proven redundant.
- Given a non-tail call or conflicting initial/backedge facts, when optimized,
  then the call or required check survives.

## Implementation

Changing arguments become header phis and unchanged arguments remain the
original formal values. Before mutating the CFG, the range solver can prove
an outgoing integer argument constant at the original call block; only
that incoming phi operand is replaced. Ordinary whole-program constant
propagation may subsequently specialize the preheader operand when all
external calls agree. The range solver already evaluates each phi operand
at its predecessor and natural-loop analysis discovers the new backedge.

Known bits of an additive recurrence are seeded by its non-recurrent
incoming values and restricted to the low bits preserved by every constant
stride, including wrapping arithmetic. Pointer alignment meets the facts
at the individual predecessor blocks, so a guard on one edge cannot
justify an alignment claim at the header by itself. Unsupported recurrences
retain conservative facts.

The early tail-recursion pass exposes the loop before unrolling, range
folding, induction simplification and dead-store elimination. The late
pass remains for shapes exposed by subsequent optimization; fixed-point
replays revisit those loops. The legalization-only pipeline is unchanged.

Reference: [LLVM tail recursion elimination](https://llvm.org/doxygen/TailRecursionElimination_8cpp_source.html)
and [ScalarEvolution](https://llvm.org/doxygen/classllvm_1_1ScalarEvolution.html)
describe the corresponding SSA representation and recurrence analysis (Apache
2.0 with LLVM exception). The implementation uses the repository's existing
IR and analyses; no external code is imported.
