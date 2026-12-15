# O0105 — Hot/cold block splitting

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Analysis** | [`IrBranchProbabilities`](../../PowerBasic.Compiler/Ir/Analysis/IrBranchProbabilities.cs) |
| **Oracle fixture** | [`O0105.BAS`](../../tests/diff/O0105.BAS) (each available dialect, optimizer on/off) |
| **Source** | [`MachineBranchCleanup.SplitColdBlocks`](../../PowerBasic.Compiler/Backend/MachineBranchCleanup.cs) |
| **Tests** | [`MachineColdBlockSplittingTests`](../../PowerBasic.Compiler.Tests/Backend/MachineColdBlockSplittingTests.cs) |
| **Stage** | Assembler layout |
| **Related** | [O0104](O0104-block-placement.md), [O0106](O0106-trace-formation.md), [P0006](P0006-header-squeeze.md) |

## The idea

Error handling, diagnostics and rarely-taken arms are moved out of the hot
instruction stream entirely — to the end of the procedure, or to a separate cold
region of the image. The hot code then occupies fewer cache lines (or, on an
8086, fewer prefetch-queue refills and fewer bytes between the instructions that
actually run).

## Applies to

```basic
DIM i%, a%(0 TO 999)
FOR i% = 0 TO 999
  IF a%(i%) < 0 THEN
    PRINT "negative element at"; i%      ' cold: emitted inside the loop today
    PRINT "aborting"
    EXIT FOR
  END IF
  a%(i%) = a%(i%) * 2
NEXT
```

## Implementation

Late machine branch cleanup consumes projected SSA edge estimates on each
conditional guard. Hand-built machine functions without an estimate map may
use the conservative runtime-call hint. Forward, single-entry
blocks along an exclusive arm move to the procedure tail; shared joins
stay in place. The explicit edge-probability overload instead uses normalized
estimates (cold at most 20%, hot at least 80%) and declines missing estimates. The guard keeps its original branch targets,
or inverts its condition when the old fall-through was the cold arm. Block
labels and successor lists stay intact. The ordinary assembler emits fixups
for the final order and relaxes them after layout, including the 8086 long
conditional spelling.

The pass runs under the existing optimized-machine gate. It leaves ambiguous
arms, indirect control flow, inline assembly and address-taken blocks alone.
The focused fixture checks layout, both branch outcomes, long and short
encodings, optimizer gating and dialect-wide output comparison. The shared
vintage-oracle fixture runs in both optimizer modes under each available
dialect, comparing raw RESULT.TXT bytes.

## Region and probability contract

The selector projects O0104's SSA edge probabilities onto the actual machine
block that exits each source block. The shared `IrBranchProbabilities` analysis
from PR #724 is reused verbatim so this branch builds independently of its merge.
No probabilities are attached to opaque control flow. A missing or neutral
estimate does not designate a production cold edge.

A cold region consists of the reachable blocks of its rare successor that are
not reachable from the hot successor without crossing the guard, and have no
external predecessor except the guard at the region entry. Branching regions
and internal joins are allowed; shared joins, the function entry and backward
edges to the guard stay outside. Only explicit transfers or verified
fallthroughs may be moved. A changed cold fallthrough may be repaired with an
explicit jump; a changed hot fallthrough must be the invertible guard. Preserve
the cold partition in later jump-target placement.

## Integration considerations

- Edge estimates come from [O0104](O0104-block-placement.md); splitting is a
  layout consequence, not another analysis.
- Machine blocks and their symbolic labels are the region-relocation facility;
  unlike byte copying, this leaves relocation sites to the normal emitter.
- A relocated arm may exceed the ±127-byte short-branch range; the assembler
  encodes and relaxes branches after the move ([O0035](O0035-jump-relaxation.md)).

## Requirements and acceptance

- **Must:** identify a rare arm from a two-successor machine CFG guard using
  known error/termination or diagnostic runtime calls (not arbitrary user
  procedure names). A single-entry cold block or exclusive region is moved behind the hot body,
  keeping the procedure entry, labels, instruction order within each block and
  CFG successor sets unchanged.
- **Must:** never introduce a new hot-path jump. If the preceding block falls
  into the cold arm, the guard must be invertible to fall into its other arm
  instead. Otherwise leave the layout alone. Every fallthrough must still reach its original destination; a cold exit may
  gain an explicit jump to that destination.
- **Must:** decline opaque inline assembly and address-taken block operands.
  Apply the move in optimized x86 machine layout, before branch straightening
  and assembler jump relaxation; the unoptimized path is unchanged.
- **Should:** preserve relative order within hot and cold groups, make repeated
  late cleanup safe, and accept explicit edge probabilities (cold ≤ 20%, hot ≥ 80%)
  without guessing missing edges. An exclusive region may branch and rejoin internally; a shared hot/cold join
  stays hot. The selector supplies O0104's estimates to the late pass.
- **Could:** extend static estimates with measured profile data.
- **Won't:** outline a new function or section, invent a profile, or duplicate
  cold instructions.

Given a conditional guard, a diagnostic arm and a normal continuation, when
optimized machine layout runs, then the diagnostic follows the normal body and
both original branch outcomes still reach their original labels. Given an
implicit fall-through into that arm, the inverse condition must target the
cold arm and the hot arm must become the fall-through. Given an exclusive branching cold arm, its blocks move in original
order without moving the shared join. Given an optimized SSA guard with a biased
edge, the production selector and late layout relocate the arm without a manually
provided probability map. Given an explicit probability map, only
strongly biased guards qualify. Given an ambiguous or opaque CFG, layout must
remain unchanged. Given a diagnostic arm beyond short
branch range, the assembler must encode a valid long branch.

Reference: [LLVM MachineBlockPlacement](https://www.llvm.org/docs/doxygen/MachineBlockPlacement_8cpp_source.html)
(Apache-2.0 with LLVM exceptions), consulted for the CFG/probability-based
layout principle only. This pass uses the existing machine CFG and branch
cleanup, not upstream implementation code.
