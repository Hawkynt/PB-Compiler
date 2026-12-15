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

Must: a separate DOS MZ launcher owns the INT 08h hook, runs the unchanged
baseline with DOS EXEC, and restores the previous vector before writing
samples or returning the child exit status. It chains every tick, including
when the bounded 4096-observation buffer is full. No DOS service is called
from the interrupt handler. The launcher passes its own PSP command tail
through to the child. It recognizes the near code segment via CS=SS and
the immediately preceding MZ PSP's signature and parent PSP field; it
ignores other segments, including DOS/BIOS and descendants of the child.
A run with no samples is a valid empty capture.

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

Should: improve global inference for loops and joins. DOS interrupt
services and EXEC behavior follow the MS-DOS programmer's reference
(https://www.pcjs.org/documents/books/mspl13/msdos/dosref40/). Stale structural matching is tracked separately in O0404; exact-image
capture matching must fail closed until then.

Reference: LLVM BOLT's documented build-ID checking and sample mapping
(https://llvm.org/docs/AdvancedBuilds.html). This is an original text format
and implementation; no external source code is reused.

## DOS timer collector (O0405 contract)

Must: an opt-in `--sample-runner FILE` with `--sample-map CAPTURE` writes a
small DOS MZ launcher beside the baseline executable. Copy the three files to
the same DOS directory; execute the launcher instead of the baseline, forwarding
its command tail to the baseline. Basename-only DOS 8.3 names are required for
the executable and capture. The launcher owns the INT 08h hook around DOS
EXEC (4B00h), not the child: child termination returns to the parent for
cleanup. It must chain the previous handler with the original interrupt frame,
preserve registers and flags, never invoke DOS from the ISR, and restore the
vector before opening/writing the capture. The BIOS timer frequency is unchanged.
Programs that replace INT 08h, remain resident or forcibly terminate the
launcher are outside the collector contract.

The sample-enabled executable starts with an unconditional near jump over a
32-byte identity marker at image offset 3. This marker is SHA-256 of the
unrelocated linked code and data with the marker zeroed. The ordinary capture
fingerprint remains SHA-256 of the resulting image, including the marker. The
launcher identifies the first observed code segment with that marker, then
records only that segment's interrupted IPs. It stores at most 4096 samples
(first observations retained, excess discarded), with no writes beyond that
buffer. No marker match yields a valid empty capture. The same baseline is
rebuilt for sample use; the relinked image's marker is regenerated.

The runner replaces the map header file with a binary capture on successful
EXEC and collection. All numeric fields are little-endian:

- eight magic bytes: ASCII `PBCSMP2` followed by NUL;
- 32 raw SHA-256 fingerprint bytes;
- 16-bit observed code segment (zero when no samples);
- 16-bit count (0..4096);
- exactly count 16-bit IP values.

Given a matching binary capture, when `--sample-use` is run, then its samples
are attributed exactly as for text captures. Truncation, excess bytes and
out-of-range counts are errors. Given no observations, the baseline layout
must remain byte-identical. Given no sampling flags, the compiler must emit
the ordinary image without the marker or launcher.

Should: preserve the child exit status on successful capture; report capture
or EXEC failure via nonzero exit status. Could: improve global inference for
joins and loops. Won't: reprogram the PIT, recover branch histories from
point samples, or implement O0404 structural matching in this collector.

References (behavior only, original implementation):
[Ralf Brown's Interrupt List: EXEC](https://fd.lod.bz/rbil/interrup/dos_kernel/214b.html),
[DOS get/set interrupt vector](https://www.osfree.org/doku/doku.php?id=en%3Adocs%3Ados%3Aapi%3Aint21%3A25)
and [IRQ0 timer semantics](https://dosbench.org/guide/int08).

## Still planned

- the DOS timer/PIT sampling hook and bounded target-side sample buffer;
- profile file/CLI plumbing that turns captured CS:IP values into
  `PostLinkIpSample` input automatically;
- richer global flow reconstruction for under-determined joins and loop flow;
- stale-profile structural matching across changed binaries
  ([O0404](O0404-stale-profile-matching.md)).
