# O0106 — Trace formation and superblock tail duplication

| | |
|---|---|
| **Status** | ✅ Implemented — bounded SPEED-mode SSA trace formation and tail duplication |
| **Stage** | Mid-end + layout |
| **Source** | [`TraceFormation`](../../PowerBasic.Compiler/Ir/Passes/TraceFormation.cs), [`IrMiddleEndPipeline`](../../PowerBasic.Compiler/Ir/Passes/IrMiddleEndPipeline.cs), [`TargetCost`](../../PowerBasic.Compiler/CodeGen/TargetCost.cs) |
| **Tests** | [`TraceFormationTests`](../../PowerBasic.Compiler.Tests/Ir/TraceFormationTests.cs), [`TraceFormationObservableTests`](../../PowerBasic.Compiler.Tests/Backend/TraceFormationObservableTests.cs), [`trace-formation.bas`](../../tests/oracles/trace-formation.bas) in [`run-diff-tests.sh`](../../scripts/run-diff-tests.sh) |
| **Related** | [O0104](O0104-block-placement.md), [O0105](O0105-hot-cold-splitting.md), [O0038](O0038-instruction-scheduling.md) |

## The idea

Group the blocks along a likely execution path into a **trace**, then optimize
and schedule across the whole trace instead of block by block. Where a small
join block interrupts a trace, **duplicate** it into each predecessor
(tail duplication), producing a *superblock* with a single entry — which gives
the scheduler and the value analyses a much longer straight-line run to work
with.

This is the transformation that makes [O0038](O0038-instruction-scheduling.md)'s
windows big enough to matter: today every label ends a window.

## Applies to

```basic
DIM i%, a%(0 TO 99), s%
FOR i% = 0 TO 99
  IF a%(i%) > 0 THEN s% = s% + a%(i%) ELSE s% = s% - a%(i%)
  s% = s% AND 32767                    ' the join block
NEXT
```

## Before O0106

The join (`s% = s% AND 32767`) ends both arms' scheduling windows and clears the
CSE cache at the merge unless `RetainPastMerge` applies.

## Specification

### Must

- In the SPEED optimizing SSA pipeline, form a trace through small reachable
  joins with at least two distinct direct incoming edges. Extend unconditional
  predecessors in place; split conditional incoming edges so the cloned tail
  executes only on the edge that originally reached it. Require at least one
  unconditional incoming edge (a removable jump). Reject parallel edges,
  indirect predecessors and natural-loop headers.
- Rank eligible joins by observed incoming edge counts when an IR profile is
  supplied through `IrModule.Profile`, otherwise by the estimated incoming edge likelihoods. An
  unconditional edge has probability one; a conditional edge leading away
  from an immediate return/unreachable alternative is favored, and otherwise
  the two outcomes have equal weight. Break ties in original block order.
  This conservative local policy works without the pending O0104 pass.
- Resolve each join phi using its own incoming predecessor; clone instructions
  in their original order, including the terminator, into the arms, eliminating
  the join and all jumps to it from unconditional predecessors. Conditional
  predecessors keep their other edge and branch directly to an edge-local
  copy. Return, unconditional and two-way conditional tails are supported. Do not execute anything speculatively.
- Repair successor phi edges and, for a sole unconditional continuation with
  no other predecessor, merge escaping definitions there. Decline other
  escaping definitions, loop-header joins, address-taken blocks, source-empty
  loops, opaque control flow, allocations and unsupported instructions.
- Price each candidate with a target-dependent cap on extra non-phi IR
  instructions (a code-size proxy, not an encoded-byte guarantee); multiply
  the body cost by the number of additional copies and count extra terminators
  and continuation merge phis conservatively. Never duplicate under SIZE, in the
  faithful pipeline, or when the budget is zero.
- Leave valid SSA, including exact use lists; invalidate CFG/value analyses
  after changes and run before GVN so both extended arms are visible to CSE.

### Should

- Break equally ranked candidates in function block order; remove one join per
  accepted candidate. Do not select a join with only conditional predecessors:
  splitting it would remove no unconditional jump. Use the existing IR cloning
  and verification infrastructure.
- Preserve output bytes in every dialect and both optimizer modes.

### Could / won't

Arbitrary region cloning, indirect edges, all-conditional joins and general
multi-exit SSA repair are outside this bounded implementation. O0104 can
supply richer static estimates when available. No speculative instruction
motion or new scheduler is needed.

## Behaviour (Given / When / Then)

- Given a small diamond with distinct phi inputs, when the trace pass runs,
  then both arms contain their own tail and use their respective input.
- Given a conditional incoming edge and an unconditional incoming edge, when
  the join is duplicated, then the conditional edge receives its own copy
  without executing it on the bypass path.
- Given two eligible joins and a profile preferring the later join, when one
  transform runs, then the hotter join is selected first.
- Given multiple unconditional predecessors, when the join is duplicated,
  then each predecessor receives its own tail within the aggregate budget.
- Given a successor phi or a sole continuation reading the join result, when
  the join is duplicated, then the successor receives the correct values on
  both edges and verification succeeds.
- Given a join over budget, an address-taken join, or opaque control flow,
  when the pass runs, then it leaves the CFG unchanged.
- Given SIZE, balanced or faithful optimization, when the pipeline is built,
  then this growth transform is absent.

## Now

`TraceFormation` is part of the optimizing SPEED middle end before GVN.
Unconditional predecessors physically receive the tail's instructions, so
the previous join label and its incoming jump no longer interrupt the trace.
For conditional edges the copy is placed immediately after its source block;
the bypass remains unchanged. Repeated passes can extend eligible traces.

`TargetCost.MaxTraceDuplicationInstructions` permits 2 additional IR operations
on fetch-bound targets, 4 on the 386 and 6 on later targets; SIZE and balanced
return zero. Targetless SPEED pipelines use the conservative default of 4.

The structural tests exercise both incoming values, multi-predecessor
joins, conditional edges and exits, use-list/dominance verification and
profile selection. They also show a concrete GVN win: the two redundant
multiplications are unavailable before duplication but removed afterward.
The observable test compares faithful, balanced and SPEED output across
the dialect enum. The differential harness additionally runs the shared
fixture against every available genuine compiler/interpreter in faithful
and SPEED modes; missing oracle toolchains retain the existing skip policy.

## References

Hwu et al., [The superblock: An effective technique for VLIW and superscalar
compilation](https://doi.org/10.1007/BF01205185), 1993, describes trace selection
and tail duplication. LLVM's [TailDuplicator](https://llvm.org/docs/doxygen/classllvm_1_1TailDuplicator.html)
(Apache-2.0 with LLVM exception)
is a machine-IR reference for bounded duplication; its code is not reused.
The SSA implementation derives from the local IrCloner and CFG invariants,
not a translation of an external implementation. No dependency is added.
