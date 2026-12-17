# O0274 — Profile-guided code layout

| | |
|---|---|
| **Status** | ✅ IR and native basic-block layout consumers implemented |
| **Stage** | IR middle-end consumer → backend/linker layout integration |
| **Source** | `Ir/Passes/ProfileGuidedCodeLayout.cs`, `Ir/Passes/IrMiddleEndPipeline.cs`, `Backend/InstructionSelector.cs`, `CodeGen/CodeGenerator.PostLinkProfile.cs`, `CodeGen/CodeGenerator.Backend.cs` |
| **Tests** | `ProfileGuidedCodeLayoutTests`, `O0274ProfileGuidedCodeLayoutTests`, `PostLinkLayoutTests` |
| **Related** | [O0104](O0104-block-placement.md), [O0268](O0268-profile-collection.md), [O0360](O0360-basic-block-fragments.md) |

## The idea

Arrange functions and blocks by observed execution so that the hot path is
contiguous — improving instruction-cache, TLB and branch-predictor behavior on
386-era and later targets, and prefetch-queue and code-fetch traffic on an 8086.

This entry is the *umbrella intent*; the concrete binary-layout work continues in
the [O0360](O0360-basic-block-fragments.md) through
[O0406](O0406-layout-assertion-battery.md) family, where whole-program function
clustering, relocatable fragments, post-link placement and cleanup belong.

## IR middle-end implementation

`ProfileGuidedCodeLayout.Run` consumes observed **current-CFG edge counts** after
the profile layer has resolved its stable identities to `IrBasicBlock` objects. It
then changes only `IrFunction.Blocks` order:

- the entry block remains first;
- the next block is chosen from dominance-ready blocks, preferring the hottest
  observed edge out of the block just placed, then overall block heat;
- equal evidence is resolved by the original order, so output is deterministic;
- unreachable blocks keep their original relative order;
- duplicate edge samples are accumulated with saturating `ulong` arithmetic;
- an empty or all-zero profile is a strict no-op;
- explicit object-based profile edges that are foreign to the function or absent
  from its current CFG are rejected; attached stable profiles are matched only
  against surviving edges;
- functions with `ON ERROR`/`RESUME` or inline assembly are left untouched because
  their visible CFG is incomplete or opaque.

The dominance-ready restriction is deliberate. Physical layout is not CFG
semantics, but keeping every dominator before its descendants preserves the
linear def-before-use property expected by simple IR consumers while still
allowing hot joins to move in front of cold sibling arms.

The optimized hosted middle end applies the attached module profile after its
final transformations. Emitters walking `IrFunction.Blocks` see the resulting
physical order directly.

The native x86-16 `InstructionSelector` still selects in reverse postorder so
SSA definitions precede their uses. After selection and phi copies, it moves
complete machine-block groups (including synthetic internal blocks) in the
planned profile order, provided the observed adjacent-edge weight strictly
improves. The existing machine branch cleanup then realizes fall-throughs and
conditional inversions without changing CFG semantics.

Set `CodeGenerator.LayoutProfile` before compilation to supply an IR profile
for standalone native output. Disabled optimization and missing or unusable
profiles preserve the ordinary layout. For linked images the existing
`PostLinkProfile` / `Linker.UsePostLinkProfile` path remains available, using
the O0276 fragment planner and rewriter independently.

Regression coverage in `ProfileGuidedCodeLayoutTests` for hot diamonds, hot loops, stable
unreachable blocks, no-profile and zero-profile no-ops, opaque-control-flow
no-ops, duplicate/saturating counts, stale/non-CFG edge rejection, IR verification,
and emitted LLVM block order. `O0274ProfileGuidedCodeLayoutTests` covers stable
profile matching, native hot-path placement, synthetic block groups, and
observable output across dialects with optimization enabled and disabled.

## Acceptance specification

- **Must:** Given an attached `IrModule.Profile`, resolve only positive counts
  for surviving current-CFG edges by stable function/block identity. Deleted
  blocks and edges are unknown, not new edges or zero-frequency evidence.
  Direct callers supplying concrete invalid edges still receive an error.
- **Must:** Given native selection, keep the reverse-postorder definition/use
  traversal unchanged. After selection and phi copies, lay out the selected
  groups in the profile order only when the observed adjacent-edge weight
  improves over the normal machine order. A group includes all synthetic
  machine blocks emitted for that IR block, in their original relative order.
  Keep the entry first and preserve transfers and instructions during placement;
  subsequent branch cleanup may remove redundant jumps or invert conditions.
- **Must:** Given no usable profile, disabled optimization or opaque control
  flow, keep the normal native layout. Hosted optimized compilation may consume
  the same IR profile at its final IR layout boundary.
- **Must:** Given the same counts, produce deterministic placement; preserve
  observable results in both optimized and faithful compilation across dialects.
- **Should:** Retain the existing O0276 linker consumer for final branch
  rewriting when a post-link profile is supplied.
- **Won't:** Add another profile format, runtime collector, or whole-program
  call-graph clustering policy; those belong to O0268 and O0361 respectively.

Reference: [LLVM MachineBlockPlacement](https://llvm.org/docs/doxygen/MachineBlockPlacement_8cpp.html)
(Apache-2.0 with LLVM exception); conceptual comparison only. The existing
O0274 planner and repository-native machine groups are reused; no external
implementation code or dependencies are imported.

## What remains outside this slice

- [O0268](O0268-profile-collection.md): instrumentation/sampling, profile files and
  profile-use CLI and cross-build identity remapping. O0274 consumes the existing
  stable identities instead of inventing a second profile representation.
- [O0360](O0360-basic-block-fragments.md): relocatable machine-code fragments and
  stable post-codegen block identities.
- Weighted whole-program call-graph placement
  ([O0361](O0361-weighted-call-graph-clustering.md)) and maximum-weighted
  fall-through placement ([O0365](O0365-maximum-weighted-fallthrough.md)).
- A **post-layout cleanup pass** — layout must not be the last machine-code step,
  because it creates new short branches, new fall-throughs and merge opportunities
  ([O0382](O0382-post-layout-branch-relaxation.md)).
