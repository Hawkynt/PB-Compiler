# O0364 — Hot-path block chaining

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Layout |
| **Source** | `Backend/HotPathBlockChaining.cs`, `Backend/MachineEmitter.cs`, `Backend/Targets/X86ProductionEmitter.cs` |
| **Verified by** | `HotPathBlockChainingTests`, `ProfileGuidedCodeLayoutTests` |
| **Related** | [O0365](O0365-maximum-weighted-fallthrough.md), [O0104](O0104-block-placement.md), [O0389](O0389-hot-trace-layout.md) |

## The idea

Order blocks by following the **highest-frequency control-flow edge** out of
each: start at the entry, chain to the hottest successor, continue until the
chain ends, then start a new chain from the hottest unplaced block.

The result is that the common path is one straight run of bytes, with the rare
edges becoming the taken branches.

## What it needs

- Edge counts ([O0268](O0268-profile-collection.md)); with static estimates
  ([O0104](O0104-block-placement.md)) the same algorithm still improves on
  source order.
- Branch-sense inversion where the chain requires it
  ([O0094](O0094-branch-inversion.md)), and re-relaxation afterwards
  ([O0382](O0382-post-layout-branch-relaxation.md)).

## Contract

- **Must:** keep entry first, follow the highest-weight unplaced successor,
  then restart at the hottest reachable unplaced block. Break ties by
  original order; append unreachable blocks in original order.
- **Must:** preserve each actual CFG edge, instruction identity (except
  branch repair), and condition. Repair displaced implicit fall-throughs
  with explicit jumps before using existing O0094 branch straightening.
  Emit through the ordinary assembler so branch distances are relaxed again.
- **Must:** only run in optimized x86-16 emission, after allocation and
  late peepholes. Skip inline assembly, indirect transfers, address-taken
  blocks and inconsistent or open-ended machine CFGs.
- **Should:** use complete current edge observations from the existing
  IR profile when labels and edges still match. If unavailable, incomplete
  or all zero, use static weights (prefer a loop-continuing successor over
  a loop exit; otherwise equal weights). Do not apply a candidate layout
  unless it strictly increases the sum of adjacent edge weights.
- **Could:** improve static frequency estimation under O0104.
- **Won't:** solve maximum-weight fall-through globally (O0365), reorder
  across procedures (O0363), or add profile collection infrastructure.

Given a hot diamond, when placement runs, then the hot arm and join are
adjacent and the rare branch is taken. Given an existing implicit edge
displaced by placement, then its destination stays unchanged. Given
cycles, equal weights, disconnected blocks or missing counts, then placement
terminates deterministically without changing observable control flow.
Given opaque control flow or optimization disabled, then the layout is
unchanged by this pass.

Reference: Pettis and Hansen, *Profile Guided Code Positioning* (PLDI 1990,
[DOI](https://doi.org/10.1145/989393.989433)); LLVM's
[block frequency terminology](https://llvm.org/docs/BlockFrequencyTerminology.html)
distinguishes edge probability from block execution frequency. This pass
implements the repository's entry-first greedy rule independently; no
external implementation code or dependencies are incorporated.
