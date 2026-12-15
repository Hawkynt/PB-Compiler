# O0399 — Profile-weighted tail merging

| | |
|---|---|
| **Status** | 🟡 Partial — profiled whole-block tails |
| **Stage** | Layout |
| **Source** | [`ProfileWeightedTailMerging`](../../PowerBasic.Compiler/Emit/ProfileWeightedTailMerging.cs), [`PostLinkLayoutRewriter`](../../PowerBasic.Compiler/Emit/PostLinkLayout.cs) |
| **Tests** | [`ProfileWeightedTailMergingTests`](../../PowerBasic.Compiler.Tests/Emit/ProfileWeightedTailMergingTests.cs) |
| **Related** | [O0095](O0095-branch-tail-merging.md), [O0391](O0391-cold-code-deduplication.md), [O0392](O0392-hot-code-duplication.md) |

## The idea

Tail merging ([O0095](O0095-branch-tail-merging.md)) trades a jump for the
bytes of a duplicate. Whether that is a win depends entirely on temperature:

- **cold tails** — merge aggressively; the jump costs nothing and the bytes are
  a page saving ([O0391](O0391-cold-code-deduplication.md));
- **hot tails** — keep them separate, or even duplicate further
  ([O0392](O0392-hot-code-duplication.md)); the extra jump is a taken transfer
  on a hot path.

One policy, driven by weight, instead of one global switch.

## Background and dependencies

- Block temperatures ([O0268](O0268-profile-collection.md)), or the structural
  approximation that error and exit tails are cold.
- The congruence machinery already used by
  [O0040](O0040-identical-code-folding.md).
- A single arbiter for merge-versus-duplicate, so the two passes cannot fight
  each other across recompiles.

## Requirements (MoSCoW)

- **Must:** with an explicit post-link profile, share congruent cold tails within a
  function, retain hot and unknown tails, and preserve all observable effects.
  A tail is cold when its observed block count (or incident edge count, whichever
  is greater) is at most one percent of the greatest observed block heat in that
  function. A zero count is evidence only when explicitly supplied; absent
  observations and all-zero functions do not justify merging.
- **Must:** use the earliest eligible cold copy as survivor in final physical
  order. Keep the duplicate's stable block ID and entry as a forwarding jump.
  Require a strict reduction in final code size and leave the input unit intact.
- **Must:** compare complete machine-block bodies and relocation semantics, not
  just bytes. Only non-entry terminal blocks (return or unconditional branch to
  the same successor) are eligible. Reject references into a removed interior,
  unsupported/opaque code and bodies that cannot pay for a three-byte near jump.
  Let the existing linker rewriter rebuild and relax branches and remap offsets.
- **Should:** run after profile-guided placement and before final link fixups,
  with the same stable block IDs; no profile means no change.
- **Could:** split a common suffix inside a machine block once instruction-boundary
  metadata is available.
- **Won't:** proactively clone shared hot code here (O0392); keeping separate hot
  copies is the other side of this policy. No new profile or object format.

## Observable behavior

- Given two equivalent, explicitly cold tails and a hotter block, when linking
  with the profile, then the later tail forwards to the earlier one and the
  image shrinks without changing the result of either path.
- Given hot or unobserved tails, conflicting fixups, an interior reference or
  no positive profile evidence, when linking, then those copies remain separate.
- Given the same original unit and profile, when linking repeatedly, then the
  same bytes, fragment identities and fixups result.

Reference: [LLVM branch folding](https://llvm.org/docs/doxygen/BranchFolding_8cpp.html)
and [machine block placement](https://llvm.org/docs/doxygen/MachineBlockPlacement_8cpp.html)
describe the general size/frequency trade-off (Apache-2.0 with LLVM exceptions).
The PB-specific policy and implementation use the existing linker metadata;
no upstream implementation code is imported.

## Implementation status

The linker now applies the policy to complete congruent cold machine-block
tails after profile-guided placement. It preserves hot copies and keeps
unknown temperatures unchanged. Sub-block suffix discovery and cross-dialect
oracle verification remain outstanding; the general O0095 suffix machinery
is not yet available.
