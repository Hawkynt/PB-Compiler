# O0371 — Steady-state code clustering

| | |
|---|---|
| **Status** | ✅ Explicit phase-profile clustering over O0360-aware linked fragments |
| **Source** | `Emit/SteadyStateCodeClustering.cs`, `Emit/PostLinkLayout.cs`, `Emit/Linker.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Emit/SteadyStateCodeClusteringTests.cs` |
| **Stage** | Layout |
| **Related** | [O0370](O0370-startup-code-clustering.md), [O0373](O0373-phase-aware-layout.md), [O0374](O0374-hot-page-packing.md) |

## The idea

The counterpart of startup clustering: the blocks executed **repeatedly after
initialization** — the main loop, the event dispatch, the inner computation —
are packed together, so the program's resident working set during normal
operation is as small as possible.

This is the set that determines the program's actual performance; everything
else is noise around it.

## What it needs

- The same phase signal as [O0370](O0370-startup-code-clustering.md), read the
  other way round.
- A packing objective ([O0374](O0374-hot-page-packing.md)) rather than merely an
  ordering one: the goal is *fewest pages touched*, not *shortest distance*.
- Honest measurement, since "the steady state" is workload-dependent and a
  single profiling run can mislead
  ([O0403](O0403-scenario-weighted-layout.md)).

## Contract (O0371)

**Must**

- Accept explicitly phase-filtered block counts through the existing
  `PostLinkProfile` API (`AddSteadyStateBlockCount`). Positive counts identify
  the steady-state working set. Ordinary aggregate counts are not phase evidence;
  zero counts are ignored and duplicates saturate.
- After O0276 weighted layout, propose a stable partition of each fragment-aware
  function: entry #0 first, then observed steady-state blocks, then other blocks.
  Preserve relative order within both partitions and keep functions/unit order.
- Use the existing O0360/O0382 rewriter to rebuild branches and relocations.
  Score the actual rewritten byte ranges, including relaxed terminals, using
  the same word-aligned unit bases as the final link.
- With a nonzero caller-supplied `SteadyStatePageSize`, minimize the number of
  distinct code-image-relative pages occupied by positive-count fragments
  across all participating units. With zero (real-mode default), minimize
  the sum of per-function steady-state byte spans instead; DOS does not page.
  Accept only a strict improvement, and never increase the aligned code size.
- No phase observations, no improvement, or an unrepresentable candidate
  must leave the baseline intact. Opaque bytes never become fragments.

**Should:** deterministic output and unchanged exports, CFG and observable
program output for either optimizer mode and all dialects.

**Could:** use distinct training scenarios when the caller can collect them.

**Won't:** invent timestamps from aggregate counts, add a profiler or CLI format,
move whole functions across units, or claim a globally optimal permutation.
The phase-aware collector and cross-scenario weighting are separate work.

## Behavior

- Given steady-state fragments split by a cold fragment, when linking with
  phase counts, then the rebuilt image occupies fewer pages (or a smaller
  byte span for real mode) and prints the same bytes.
- Given no phase data, zero observations, or a page-count tie, when linking,
  then the baseline bytes and fragment order are retained.
- Given a code fragment that cannot be safely moved, when considering a new
  order, then retain the baseline rather than changing program semantics.

## Reference

Microsoft's [profile-guided optimization documentation](https://learn.microsoft.com/en-us/cpp/build/profile-guided-optimizations)
describes grouping temporally related blocks into pages. This is original
implementation from the repository's fragment contract and that design
principle; no external implementation code or dependencies are imported.

## Usage

Supply phase-filtered observations using stable IDs from a baseline linked image:

```csharp
var profile = new PostLinkProfile { SteadyStatePageSize = 4096 };
profile.AddSteadyStateBlockCount(new("Work", 1), 1000);
profile.AddSteadyStateBlockCount(new("Work", 3), 1000);
linker.UsePostLinkProfile(profile);
```

For address samples collected exclusively during steady state, call
`PostLinkSampleAttribution.Attribute` on the baseline and transfer its
`BlockCounts` to `AddSteadyStateBlockCount`. Leave the page size at zero for
real-mode DOS. A nonzero size models code-image-relative pages, not an actual
OS mapping or a measured page-fault rate. The implementation uses a single
stable hot-first candidate and accepts it only on a strict global objective
improvement; it is not an exhaustive layout search.
