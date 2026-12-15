# O0405 — Sample-based binary reordering

| | |
|---|---|
| **Status** | 🟡 Partial — native DOS sampling, capture ingestion and post-link relinking implemented; global flow reconstruction remains |
| **Stage** | Post-link |
| **Source** | `Emit/PostLinkLayout.cs`, `Emit/DosSampleCapture.cs`, `Emit/DosSampleLauncher.cs`, `pbc/Driver.cs` |
| **Verified by** | `PostLinkLayoutTests`, `DosSampleLauncherTests`, `DosSampleRunnerTests`, `SampleProfileTests` |
| **Related** | [O0276](O0276-post-link-optimization.md), [O0268](O0268-profile-collection.md), [O0404](O0404-stale-profile-matching.md) |

## The idea

Consume **sampled** execution data — a timer interrupt recording the instruction
pointer, or hardware branch history where it exists — taken from the final
optimized executable, rather than counts from an instrumented build.

Two advantages over instrumentation: no instrumentation bias (the counters
themselves change the layout and the timing they measure), and the profile
describes the binary that ships.

On DOS the separate launcher hooks `INT 08h`, records the interrupted CS:IP
into a bounded buffer and writes it out after the child returns. The PIT
frequency is unchanged.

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

A point sample gives block heat directly, not the exact traversed CFG edge.
Must: retain every observed block weight and the source-side flow total.
A block with one distinct successor contributes its entire observed count
to that edge. For each function, subtract these forced incoming counts from
the observed target counts (clamped at zero). Treat the remaining observed
target counts as demands and the sampled branching blocks as supplies.

For the ambiguous edges, seed a bipartite flow network with proportional
successor-heat estimates, capped by remaining target demand. Then augment
through its residual network until no further observed demand can be met.
This can reassign earlier estimates at a join, and handles loop back-edges
without needing an acyclic CFG. If the observations are inconsistent,
distribute any remaining source supply in proportion to original successor
heat (evenly when all successor counts are absent). All outgoing inferred
edges sum to their sampled source count; only valid CFG edges are emitted.
Integer rounding is deterministic and arithmetic must not overflow.

Given two branches sharing a join, when the join's demand is already
satisfied and another successor has unmet demand, then flow is reassigned
along a residual path if one exists. Given a loop with a known entry edge,
then its forced contribution is subtracted before estimating the back-edge.
Given insufficient observations to satisfy all constraints, then the
source-side totals are still preserved; no branch history is invented or
claimed. This is a conservative estimate, not a reconstruction of actual
execution frequencies. Hardware branch records can later populate
`PostLinkProfile` directly without changing O0276.

Reference: LLVM's documented sample profile flow inference (behavioral
reference only, https://llvm.org/docs/doxygen/SampleProfileInference_8cpp_source.html).
The residual network here is an independent implementation.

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

Must: a separate DOS MZ launcher owns the INT 08h hook, runs the unchanged
baseline with DOS EXEC, and restores the previous vector before writing
samples or returning the child exit status. It chains every tick, including
when the bounded 4096-observation buffer is full. No DOS service is called
from the interrupt handler. The launcher passes its own PSP command tail
through to the child. It recognizes the near code segment via CS=SS and
the immediately preceding MZ PSP's signature and parent PSP field; it
ignores other segments, including DOS/BIOS and descendants of the child.
A run with no samples is a valid empty capture. Programs that replace INT 08h,
remain resident, forcibly terminate the launcher, or replace the baseline file
after launcher generation are outside this collector contract.

With `--sample-map FILE --sample-launcher LAUNCH.EXE`, the compiler also
writes the launcher. Place the baseline and launcher in the same DOS
directory and run the launcher with the baseline's ordinary arguments.
The target and capture names must be distinct DOS 8.3 names. The launcher
replaces FILE (its basename in that directory) with a binary capture:

- 8 bytes ASCII `PBCSMP2\0` (the final byte is NUL);
- 32 raw SHA-256 fingerprint bytes;
- little-endian 16-bit program load segment and sample byte count;
- that many bytes of little-endian 16-bit sampled IPs (up to 8192 bytes).

The load segment is zero when no target sample was captured. A short or
overlong binary capture is rejected. `--sample-use FILE` accepts this
format or the external text format above without changing the baseline.

Must: reject invalid binary captures (including odd byte counts, truncation
and trailing bytes), preserve the baseline for an empty capture, and preserve
the child exit code when collection succeeds. Must: refine ambiguous branch counts globally while retaining source conservation. DOS interrupt
services and EXEC behavior follow the MS-DOS programmer's reference
(https://www.pcjs.org/documents/books/mspl13/msdos/dosref40/). Stale structural matching is tracked separately in O0404; exact-image
capture matching must fail closed until then.

Reference: LLVM BOLT's documented build-ID checking and sample mapping
(https://llvm.org/docs/AdvancedBuilds.html). This is an original text format
and implementation; no external source code is reused.

## Still planned

- richer global flow reconstruction for under-determined joins and loop flow;
- stale-profile structural matching across changed binaries
  ([O0404](O0404-stale-profile-matching.md)).
