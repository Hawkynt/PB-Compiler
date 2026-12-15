# O0405 — Sample-based binary reordering

| | |
|---|---|
| **Status** | 🟡 Partial — final-address block attribution, sampled block weights, edge-flow inference and relink consumption implemented; DOS sampler/CLI producer remains |
| **Stage** | Post-link |
| **Source** | `Emit/PostLinkLayout.cs` (`PostLinkSampleAttribution`, `PostLinkProfile`, `PostLinkLayoutPlanner`) |
| **Related** | [O0276](O0276-post-link-optimization.md), [O0268](O0268-profile-collection.md), [O0404](O0404-stale-profile-matching.md) |

## The idea

Consume **sampled** execution data — a timer interrupt recording the instruction
pointer, or hardware branch history where it exists — taken from the final
optimized executable, rather than counts from an instrumented build.

Two advantages over instrumentation: no instrumentation bias (the counters
themselves change the layout and the timing they measure), and the profile
describes the binary that ships.

On DOS the eventual producer is concrete: hook `INT 08h` or reprogram the PIT,
record CS:IP into a buffer, write it out at exit. This entry now implements the
post-link half of that contract; target-runtime collection remains in the
profile-generation infrastructure rather than inside the linker.

## Implemented attribution

Every `LinkedImage` now exposes the final O0360 fragment address map. A
`PostLinkIpSample` is an offset in that final code image plus a count.
`PostLinkSampleAttribution.Attribute`:

- binary-searches the final non-overlapping fragment ranges;
- attaches each mapped sample to stable `(function, block-id)` identity;
- ignores samples in deliberately opaque runtime/direct-emitter/foreign regions;
- rejects sample offsets outside the linked code image and malformed overlapping
  block maps.

The resulting `PostLinkProfile` stores saturating `ulong` block and edge counts,
independent of the original addresses. It can therefore be consumed by a later
link of the same fragment identities.

## Point-sample edge inference

A point sample gives block heat directly, not the exact traversed CFG edge. The
implemented inference is deliberately explicit about that information loss:

- one-successor block: its observed outgoing flow belongs to that edge exactly;
- multiple successors: distribute the source block count in proportion to the
  observed successor block heat;
- if none of the successors was sampled, split the source flow evenly;
- the allocated outgoing edge counts always sum back to the sampled source count.

This is a conservative source-side flow-conservation estimate, not a claim that
point sampling recovered branch history it never observed. Hardware branch
records can later populate `PostLinkProfile` edge counts directly without
changing O0276.

`PostLinkLayoutPlanner` validates every sampled edge against the PBU2 CFG and
fails closed on stale/nonexistent block edges before those counts can change
layout.

## Sample capture ingestion contract

Must: preserve the baseline image's identity when converting DOS CS:IP samples
to stable block counts; reject stale captures, malformed records and incompatible
output modes. The capture input is plain ASCII text:

    PBCSAMPLE1 <64 hexadecimal SHA-256 digits>
    BASE <four hexadecimal digits>
    <CS hex> <IP hex>
    <CS hex> <IP hex>

The header fingerprint is SHA-256 of the baseline linked code followed by its
data. BASE is the actual load segment of the MZ image, not its PSP. Each
subsequent line records one interrupt observation; repeats count repeatedly.
Only observations in the program's near code segment and within its image
are attributed; DOS, BIOS and other segments are ignored. Empty captures are
valid and must leave the baseline layout unchanged. The profile is applied
only after rebuilding the exact baseline; no address from a different build
may be guessed at.

Given a baseline emitted with `--sample-map FILE`, the file contains the
fingerprint header. When the load segment and observations from an external
sampler are appended and the same build is repeated with `--sample-use FILE`,
the linker attributes the samples and applies its existing layout policy.
These switches are mutually exclusive and require DOS MZ executable output.
Without either switch, compilation retains its existing behavior.

Should: collect samples with a bounded DOS timer hook and restore the old
interrupt vector before exit. Could: improve global inference for loops and
joins. Stale structural matching is tracked separately in O0404; exact-image
capture matching must fail closed until then.

Reference: LLVM BOLT's documented build-ID checking and sample mapping
(https://llvm.org/docs/AdvancedBuilds.html). This is an original text format
and implementation; no external source code is reused.

## Still planned

- the DOS timer/PIT sampling hook and bounded target-side sample buffer;
- profile file/CLI plumbing that turns captured CS:IP values into
  `PostLinkIpSample` input automatically;
- richer global flow reconstruction for under-determined joins and loop flow;
- stale-profile structural matching across changed binaries
  ([O0404](O0404-stale-profile-matching.md)).
