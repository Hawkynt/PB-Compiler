# O0370 — Startup code clustering

| | |
|---|---|
| **Status** | ✅ Implemented for phase-profiled relocatable x86-16 blocks and adjacent functions |
| **Stage** | Layout |
| **Source** | `Emit/PostLinkLayout.cs` (`PostLinkPhase`, `PostLinkProfile`, `PostLinkSampleAttribution`, `PostLinkLayoutPlanner`, `PostLinkLayoutRewriter`), `Emit/Linker.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Emit/PostLinkLayoutTests.cs` (phase attribution, layout, stale identity, executed branch/function equivalence and dialect matrix) |
| **Related** | [O0371](O0371-steady-state-clustering.md), [O0373](O0373-phase-aware-layout.md), [O0375](O0375-working-set-minimization.md) |

## The idea

Everything that runs **once, at startup** — argument parsing, table
initialization, file opening, mode setting — belongs on the minimum number of
pages, together, and away from the code that runs afterwards. Otherwise it is
scattered through the hot region, occupying cache lines and pages it will never
need again.

For a DOS program the equivalent benefit is load time and the code-fetch traffic
of the initialization itself.

## What it needs

- A phase signal: either a profile with timestamps
  ([O0362](O0362-temporal-function-clustering.md)) or the structural observation
  that a block is reachable only from the program's entry prologue and never
  from a loop.
- Placeable fragments ([O0360](O0360-basic-block-fragments.md)).
- It pairs with [O0371](O0371-steady-state-clustering.md): separating the two
  phases is one decision with two names.

## Requirements and acceptance

- **Must:** accept separate startup and steady-state observations against the
  stable block identities used by O0276. A positive startup count and no positive
  steady-state count identify a startup-only block in the supplied profile.
- **Must:** keep block #0 first, and pack the remaining startup-only blocks
  immediately after it within each relocatable function. Preserve relative order
  within each phase, using the existing weighted layout when it improves
  fall-through. Phase separation takes priority over that weighted objective.
- **Must:** group adjacent, independently returning functions with positive
  startup evidence and no steady-state evidence before other functions when
  the same run contains steady-state evidence. Preserve the first function in
  each run, opaque gaps, unit boundaries and the order inside each group.
  A function without a terminal, successor-free CFG block ending in a return
  opcode spelling is a barrier;
  retained short relative transfers crossing function boundaries prevent
  function placement in the affected run.
- **Must:** require positive steady-state evidence in the same function before
  separating phases; blocks seen in both phases or neither are not startup-only.
  Zero counts are not evidence. Unmarked profiles retain existing behavior.
- **Must:** retain all blocks, successors, exports and fixups through O0360's
  existing rewriter; never move opaque code or guess missing block boundaries.
- **Should:** accept phase-separated instruction-pointer samples through the
  existing address attribution API, retaining aggregate block and edge counts.
- **Could:** measure startup page/cache traffic on representative programs.
- **Won't:** infer program phases from ordinary heat alone, split function regions
  across opaque regions or unit boundaries, add a profiler or change the PBU
  format in this pass.
  Sampling is evidence of observed behavior, not proof of execution frequency.

### Given / When / Then

- Given interleaved startup-only and steady-state fragments, when linking with
  phase observations, then startup-only fragments are contiguous after entry,
  terminal branches are regenerated and entry exports stay valid.
- Given adjacent returning functions with interleaved phase evidence, when
  linking, then startup functions are grouped and calls/exports to moved
  functions still resolve. Given an opaque gap or crossing short transfer,
  then no whole-function movement crosses that safety boundary.
- Given a portable BASIC program in each dialect and either optimizer mode,
  when linking the same unit with and without phase placement, then the image
  changes but the executed program's output and exit status remain identical.
  The separate machine-level tests execute the moved procedures themselves.
- Given shared, unobserved, zero-count or startup-only observations without a
  steady-state comparison, when planning, then no unsupported phase placement
  is introduced.
- Given a baseline linked image and samples separated by execution phase, when
  attributing them, then both stable phase counts and ordinary aggregate counts
  are retained, and malformed sample offsets are rejected.

Reference: [Microsoft PGO basic block optimization](https://learn.microsoft.com/en-us/cpp/build/profile-guided-optimizations)
describes temporal locality of code pages. The implementation uses the existing
repository planner and rewriter; no external implementation code is reused.

## Implementation

Supply a phase-marked profile using `PostLinkProfile.AddPhaseBlockCount` or
`PostLinkSampleAttribution.AttributePhases` and pass it to
`Linker.UsePostLinkProfile` (or `CodeGenerator.PostLinkProfile` when emitting
through the linker). The planner first selects the existing weighted order if
it improves fall-through, then stably partitions it by phase. Without phase
evidence the existing weighted-only behavior is unchanged.

Whole-function placement extends the same offset-map rewrite to adjacent
relocatable regions while preserving each region's contiguity. The first
function of each run is anchored (including entry at offset zero); opaque
regions and separate units are not crossed. This does not claim globally
optimal page packing or a measured reduction in page faults.
