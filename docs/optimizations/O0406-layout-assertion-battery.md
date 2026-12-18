# O0406 — Executable-layout assertion battery

| | |
|---|---|
| **Status** | ✅ Implemented (test infrastructure, not a compiler pass) |
| **Stage** | Test architecture |
| **Source** | `Emit/ExecutableLayoutMetrics.cs`, `Emit/LinkedLayoutMap.cs`, `Emit/Listing.cs`, `CodeGen/CodeGenerator.Units.cs` |
| **Verified by** | `ExecutableLayoutMetricsTests`, `ExecutableLayoutBatteryTests` and `tests/layout/LAYOUT.BAS` (execution oracle remains separate) |
| **Related** | [O0177](O0177-cycle-estimate-battery.md), [O0374](O0374-hot-page-packing.md), [O0375](O0375-working-set-minimization.md) |

## Why it belongs in this list

The existing battery model — compile one `NOINLINE SUB`, inspect its bytes —
cannot express a single claim in the layout family. "These two procedures are
adjacent" and "the hot set fits two pages" are properties of the **whole image**,
not of one procedure's instruction sequence.

Without assertions for them, every layout optimization would be unfalsifiable.

## The shape

A separate `LAYOUT.BAS` suite with profile inputs and image-level assertions:

```basic
' @scenario FrequentlyPairedFunctionsAreAdjacent
' @profile   MainToParse 100000
' @profile   ParseToDecode 95000
' @profile   ParseToError 3
' @assert    adjacent-functions Parse Decode
' @assert    cold-section ParseError
' @assert    hot-pages-at-most 2
' @assert    weighted-fallthrough-ratio-at-least 0.90
' @assert    weighted-branch-distance-less-than-unoptimized
' @assert    startup-pages-less-than-unoptimized
```

## The metrics worth reporting

weighted fall-through ratio · weighted branch distance · hot cache lines
touched · hot pages touched · startup working-set pages · estimated
instruction-cache misses · estimated iTLB misses · hot-to-cold transfers ·
short-versus-long branch count · padding bytes inside the hot region.

## What it needs

- The image map the compiler already produces for `--list` (`Emit/Listing.cs`),
  extended with block boundaries and temperatures.
- A profile input format ([O0268](O0268-profile-collection.md)) and a replay
  that computes the metrics from a trace plus a layout.
- The same separation of concerns as
  [O0177](O0177-cycle-estimate-battery.md): these metrics judge **quality**; the
  differential oracle judges **correctness**, and neither substitutes for the
  other.

## Assertion contract

**Must:** replay the same stable block/edge counts against the final linked
ranges of both layouts, not pre-link offsets or optimizer estimates. Missing
positive-count identities, duplicate identities and invalid/overlapping ranges
are errors, not zero-cost results. Zero-count entries do not contribute.
Use explicit positive page and cache-line sizes (default 4096 and 64 bytes).
Offsets are relative to the linked code image; ranges are half-open.

- Given positive block counts, when replayed, then hot pages and cache lines
  are the union of every granule intersected by a hot range, including ranges
  crossing boundaries. Startup pages use a separate startup profile.
- Given positive edge counts, when replayed, then weighted adjacency is the
  fraction of edge executions whose source ends exactly at the target start;
  weighted branch distance is the count-weighted absolute byte distance from
  source end to target start. An empty edge profile has no ratio or distance.
  Adjacency is a placement proxy, not proof of an encoded fall-through.
- Given two final images and identical profile input, when comparing quality,
  then a strict improvement must be strictly better, not merely equal.
- Given named procedures with complete fragment maps, when checking adjacency,
  then their physical ranges must be contiguous and noninterleaved.
- Given a temperature derived from explicit counts, a zero-count block is
  cold only if it was explicitly profiled; missing counts are unknown.
  Hot-to-cold transfers count only known hot sources and known cold targets.

**Should:** expose the final block map and profile temperature in listings;
support a standalone layout scenario battery using the same profile replay.

**Could:** report deterministic cache/TLB estimates for a specified ordered
trace and cache geometry, and branch encoding/padding metrics when metadata
distinguishes real instructions and padding from opaque bytes.

**Won't:** treat layout quality as a correctness oracle, infer cache misses
from unordered counts, or silently classify unknown code as cold.

Reference material: LLVM's [CodeLayout model](https://llvm.org/doxygen/CodeLayout_8cpp.html)
motivates weighted physical adjacency and locality. The definitions above are
specific to this battery; no external implementation is imported.

### Encoded branches and replay input

Where the existing PBU2 terminal-control records describe a source block,
actual fall-through requires a physically adjacent successor and no explicit
transfer to it: an omitted terminal JMP, or the untaken path of a single
terminal conditional. If a positive edge has no supported terminal metadata,
the encoded fall-through ratio is unknown; physical adjacency remains
separately available. Only recorded direct conditional/unconditional relative
branches count towards short (two-byte) and long (other length) totals.
Inter-unit alignment gaps recorded by the linker count as known padding
inside the span from the first hot block to the end of the last hot block;
opaque bytes and unrecorded alignment never count as padding.

The test suite lives under `tests/layout/`, separate from the per-procedure
optimization battery. A scenario supplies a BASIC program and explicit profile
annotations `@profile block FUNCTION BLOCK COUNT`,
`@profile edge FUNCTION SOURCE TARGET COUNT`, and
`@startup block FUNCTION BLOCK COUNT`. Assertions use invariant numbers and
unknown/malformed directives fail the test. The same profile is replayed
against both linked images. The first scenario uses a small constructed PBU
unit with independently specified machine code and control-flow metadata to
exercise actual post-link reordering without relying on unstable IR IDs.
Run the BASIC driver separately through the existing DOS execution harness
and compare its output with the known result in both optimizer modes.

### Additional metric definitions

DOS images do not contain named hot/cold text sections. For this target,
`cold-section FUNCTION` asserts a contiguous, explicitly cold function
range entirely outside the profiled hot span. Unknown temperatures and an
empty hot span cannot establish this property.

Optional ordered trace replay reports cold-start, fully associative LRU
estimates for instruction-cache lines and instruction-TLB pages. A trace
entry is a stable block ID, in execution order; every line/page in its
half-open byte range is visited in increasing address order. Capacities
are positive numbers of lines/pages. An omitted trace has unknown miss
counts; an explicitly empty trace has zero misses. The estimates are a
deterministic locality model, not claims about a specific processor.

### Implementation scope

The listing uses final linked offsets where available, and exposes mapped
blocks for units and ordinary executables when their emitter metadata is
complete. Opaque runtime bytes remain unmapped. Profiles cannot be replayed
against stale CFG edges. Annotations can also supply `@trace FUNCTION BLOCK`
in execution order for the deterministic cache model. The checked-in BASIC
driver uses PB36's linked-unit path and runs in both optimizer modes;
the existing broader dialect differential oracle is unchanged. Its complete
matrix must still be run as the independent correctness gate.
