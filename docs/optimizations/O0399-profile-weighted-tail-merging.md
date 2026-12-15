# O0399 — Profile-weighted tail merging

| | |
|---|---|
| **Status** | ✅ Implemented |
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
  A tail is cold when the maximum of its observed block count, total incoming edge
  count and total outgoing edge count is at most one percent of the greatest
  observed block heat in that function. A zero count is evidence only when explicitly supplied; absent
  observations and all-zero functions do not justify merging.
- **Must:** use the earliest eligible cold copy as survivor in final physical
  order. Keep the duplicate's stable block ID and prefix, if any, followed by a forwarding jump.
  Require a strict reduction in final code size and leave the input unit intact.
- **Must:** compare machine-block suffix bytes and relocation semantics, not just
  bytes. Candidate starts are block entries or recorded control-transfer
  instruction boundaries. Only non-entry terminal blocks (return or
  unconditional branch to the same successor) are eligible. Reject references
  into removed bytes, unsupported/opaque code and suffixes that cannot pay for
  a three-byte near jump. Preserve distinct prefix instructions.
  Let the existing linker rewriter rebuild and relax branches and remap offsets.
- **Should:** run after profile-guided placement and before final link fixups,
  with the same stable block IDs; no profile means no change.
- **Could:** discover additional suffix boundaries once complete instruction-boundary
  metadata is available.
- **Won't:** proactively clone shared hot code here (O0392); keeping separate hot
  copies is the other side of this policy. No new profile or object format.

## Observable behavior

- Given two equivalent, explicitly cold tails and a hotter block, when linking
  with the profile, then the later tail forwards to the earlier one and the
  image shrinks without changing the result of either path.
- Given different prefixes followed by the same relocation-described suffix,
  when linking with a cold profile, then both prefixes remain and the later
  block jumps to the surviving suffix.
- Given hot or unobserved tails, conflicting fixups, an interior reference or
  no positive profile evidence, when linking, then those copies remain separate.
- Given the same original unit and profile, when linking repeatedly, then the
  same bytes, fragment identities and fixups result. Profile attribution uses
  original CFG successors, not the new sharing edges.

Reference: [LLVM branch folding](https://llvm.org/docs/doxygen/BranchFolding_8cpp.html)
and [machine block placement](https://llvm.org/docs/doxygen/MachineBlockPlacement_8cpp.html)
describe the general size/frequency trade-off (Apache-2.0 with LLVM exceptions).
The PB-specific policy and implementation use the existing linker metadata;
no upstream implementation code is imported.

## Implementation status

The linker applies the policy to complete blocks and suffixes beginning at
recorded instruction boundaries, after profile-guided placement. It preserves
hot and unobserved copies. The tests execute both paths in the managed 8086
oracle and compare linked BASIC output with and without profiling across the
dialect and optimizer-mode matrix. Additional arbitrary instruction boundaries
are a separate O0095 opportunity; no byte-pattern disassembly is attempted.
External vintage-oracle and full gate runs remain separate validation.
