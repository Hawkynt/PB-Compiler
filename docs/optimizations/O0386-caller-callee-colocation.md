# O0386 — Caller/callee hot-path co-location

| | |
|---|---|
| **Status** | ✅ Implemented for relocatable same-unit O0360 fragments with explicit direct-call counts; collection and cross-unit metadata remain separate infrastructure |
| **Source** | `Emit/CallerCalleePlacement.cs`, `Emit/PostLinkLayout.cs`, `Emit/Linker.cs` |
| **Verified by** | `CallerCalleeColocationTests` (weighted adjacency, call and return relocation, stale/zero counts, opaque barriers, CFG competition, saturating counts, out-of-range retained transfers and execution output against the unprofiled image) |
| **Stage** | Layout |
| **Related** | [O0361](O0361-weighted-call-graph-clustering.md), [O0363](O0363-interprocedural-block-placement.md), [O0387](O0387-return-continuation-clustering.md) |

## The idea

Clustering by function start ([O0361](O0361-weighted-call-graph-clustering.md))
places two procedures near each other. That is coarser than it needs to be: what
should be adjacent is the caller's **hot call site** and the callee's **hot
entry** — which may be deep inside two large procedures.

Block-granular placement ([O0363](O0363-interprocedural-block-placement.md))
makes the finer decision possible.

## What it needs

- Block-level call-edge counts, not just function-level ones
  ([O0268](O0268-profile-collection.md)).
- A placement objective over **fragments**, with the call edge weighted like any
  other control-flow edge — at which point co-location falls out of
  [O0365](O0365-maximum-weighted-fallthrough.md) rather than being a separate
  rule.

## Contract

- **Must:** accept explicit, saturating block-to-entry direct-call counts in the
  post-link profile. A count is eligible only when a retained direct CALL
  relocation connects the named caller fragment to the named callee entry.
- **Must:** place fragments, not entire functions, in weighted chains using CFG
  and call edges in the same objective. Keep the first fragment of each
  contiguous movable region fixed; opaque ranges and unit boundaries are
  barriers. Do not treat adjacency of a call edge as permission to remove CALL.
- **Must:** preserve each function's identity, CFG, exports, return addresses
  and all relocations; rebuild branches against the actual physical successor.
  Decline a candidate whose relocation cannot be represented.
- **Should:** accept only strict improvement in weighted adjacency; deterministic
  original-order tie breaking, no changes without eligible positive call heat.
- **Could:** extend placement across units once imported call sites have
  fragment-level metadata. **Won't:** infer call counts from IP samples, split
  individual instructions, or change the profile-free pipeline.

Given a hot call in a non-entry caller block and an intervening cold block,
when linking with the call profile, then the callee entry is adjacent to the
hot caller block and the CALL, its continuation and exports still resolve.
Given zero, missing, stale or barrier-separated call observations, when linking,
then no interprocedural placement is applied. Given a heavier CFG edge, when
the call competes for the same adjacency, then the heavier edge wins.

The weighted-chain approach follows the algorithmic description in Pettis and
Hansen, [Profile Guided Code Positioning](https://doi.org/10.1145/989393.989433)
(PLDI 1990), extended to fragment call edges. Original implementation using
the existing linker rewriter; no external implementation code or dependencies.


## Usage and safety

Supply a `PostLinkProfile` to `Linker.UsePostLinkProfile` (or the existing
`CodeGenerator.PostLinkProfile` on its linker path) and add observations with
`AddCallCount(new("Caller", blockId), new("Callee", 0), count)`. IDs are the
function-local identities from O0360, not physical block indices in the
reordered image. The linker first applies its existing intraprocedural plan,
then scores the candidate interprocedural order against that layout.

Call acquisition is independent of placement: O0268/O0405 still own runtime
collection and CLI integration. Opaque bytes and imported calls without
fragment-level fixup metadata cannot participate. The call stays a CALL;
if its former continuation no longer follows it, the terminal branch is
regenerated. An unrepresentable retained transfer causes the candidate to be
discarded, not the original image to fail.

The regression executes a hand-assembled image through the existing 8086
emulator before and after placement, checking identical output and exit
status. Genuine all-dialect oracle comparisons remain part of the full
compiler validation gate, not a result of that constructed fixture.
