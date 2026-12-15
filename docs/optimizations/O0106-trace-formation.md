# O0106 — Trace formation and superblock tail duplication

| | |
|---|---|
| **Status** | 🟡 Partial — bounded SPEED-mode SSA joins; conditional incoming edges and profile ranking pending |
| **Stage** | Mid-end + layout |
| **Source** | [`TraceFormation`](../../PowerBasic.Compiler/Ir/Passes/TraceFormation.cs), [`IrMiddleEndPipeline`](../../PowerBasic.Compiler/Ir/Passes/IrMiddleEndPipeline.cs), [`TargetCost`](../../PowerBasic.Compiler/CodeGen/TargetCost.cs) |
| **Tests** | [`TraceFormationTests`](../../PowerBasic.Compiler.Tests/Ir/TraceFormationTests.cs), [`TraceFormationObservableTests`](../../PowerBasic.Compiler.Tests/Backend/TraceFormationObservableTests.cs) |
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

- In the SPEED optimizing SSA pipeline, form a single-entry trace starting at each predecessor of a reachable
  small join with at least two distinct unconditional incoming edges. Each
  incoming edge has probability 1; without O0104 probabilities there is no
  preference between the incoming traces. Every predecessor receives the tail.
- Resolve each join phi using its own incoming predecessor; clone instructions
  in their original order, including the terminator, into the arms, eliminating
  the join and all jumps to it. Return, unconditional and two-way conditional
  tails are supported. Do not execute anything speculatively.
- Repair successor phi edges and, for a sole unconditional continuation with
  no other predecessor, merge escaping definitions there. Decline other
  escaping definitions, loop-header joins, address-taken blocks, source-empty
  loops, opaque control flow, allocations and unsupported instructions.
- Price each candidate with a target-dependent cap on extra non-phi IR
  instructions (a code-size proxy, not an encoded-byte guarantee); multiply the body cost by the number of additional copies and count
  continuation merge phis conservatively. Never duplicate under SIZE, in the
  faithful pipeline, or when the budget is zero.
- Leave valid SSA, including exact use lists; invalidate CFG/value analyses
  after changes and run before GVN so both extended arms are visible to CSE.

### Should

- Choose deterministically in function block order; remove one join per
  accepted candidate, so duplication cannot create an endless sequence of
  new blocks. Use the existing IR cloning and verification infrastructure.
- Preserve output bytes in every dialect and both optimizer modes.

### Could / won't

Profile-ranked traces, conditional incoming edges and general multi-exit SSA repair
are outside this bounded implementation; O0104 remains the source of future
edge estimates. No speculative instruction motion or new scheduler is needed.

## Behaviour (Given / When / Then)

- Given a small diamond with distinct phi inputs, when the trace pass runs,
  then both arms contain their own tail and use their respective input.
- Given multiple unconditional predecessors, when the join is duplicated,
  then each predecessor receives its own tail within the aggregate budget.
- Given a successor phi or a sole continuation reading the join result, when
  the join is duplicated, then the successor receives the correct values on
  both edges and verification succeeds.
- Given a join over budget, an address-taken join, or opaque control flow,
  when the pass runs, then it leaves the CFG unchanged.
- Given SIZE, balanced or faithful optimization, when the pipeline is built,
  then this growth transform is absent.

## References

Hwu et al., [The superblock: An effective technique for VLIW and superscalar
compilation](https://doi.org/10.1007/BF01205185), 1993, describes trace selection
and tail duplication. LLVM's TailDuplicator (Apache-2.0 with LLVM exception)
is a machine-IR reference for bounded duplication; its code is not reused.
The SSA implementation derives from the local IrCloner and CFG invariants,
not a translation of an external implementation. No dependency is added.
