# O0373 — Phase-aware layout

| | |
|---|---|
| **Status** | ✅ Implemented for explicitly marked linker-visible phases; full dialect/oracle matrix pending validation |
| **Stage** | Layout |
| **Source** | `Emit/PhaseAwareLayout.cs`, `Emit/PostLinkLayout.cs` |
| **Tests** | `Emit/PhaseAwareLayoutTests.cs`, existing `Emit/PostLinkLayoutTests.cs` |
| **Related** | [O0370](O0370-startup-code-clustering.md), [O0371](O0371-steady-state-clustering.md), [O0403](O0403-scenario-weighted-layout.md) |

## The idea

Programs have more than two phases. A DOS application typically runs through
**startup → loading → interactive use → batch processing → shutdown**, and each
phase has its own hot set. Generating a layout that keeps each phase's code
compact — rather than optimizing one global "hot" set — minimizes the working
set *per phase*, which is what the user actually experiences.

## What it needs

- A profile segmented by phase, which means either explicit markers or a
  clustering of the temporal profile
  ([O0362](O0362-temporal-function-clustering.md)).
- A placement objective that is a **sum over phases**, weighted by their
  duration or importance ([O0403](O0403-scenario-weighted-layout.md)) — a block
  used in two phases has to sit somewhere, and the weighting decides where.


## Specification

| Priority | Requirement |
|---|---|
| Must | Accept any number of explicitly named phases with positive integral importance/duration weights and sets of stable linker-visible block identities. |
| Must | Evaluate placement by the sum of phase weight × distinct estimated pages touched, not by the sum of execution counts. A shared block is counted independently in every phase using it. |
| Must | Keep entry #0 first, preserve every fragment exactly once, and use the existing O0276 rewriter for control flow and fixups. |
| Must | Keep the original order on a tie or when no candidate improves the objective. Preserve ordinary O0276 behavior for functions without phase observations. |
| Should | Use deterministic candidate orders and reject stale block IDs in known functions and invalid phase definitions. |
| Could | Collect phase membership from timestamped samples automatically. |
| Won't | Change the profile file/CLI, move opaque code or reorder entire functions across units. |

### Placement contract

Supply a `PostLinkProfile.AddPhase(name, weight, blocks)` for each explicitly
marked interval; callers may derive the block set from the positive block counts
returned by `PostLinkSampleAttribution.Attribute` for that interval. Names are
ordinal and unique, weights are positive, and duplicate block identities denote
one membership. The profile snapshots the supplied membership.

For each movable function, estimate the working set using 4096-byte pages
relative to the function start, with the original fragment lengths. A nonempty
fragment touches every page intersecting its half-open byte range. The objective
is the weighted sum of these distinct pages per phase. It is an estimate:
branch relaxation and final unit bases can change actual page boundaries.
Neither wall-clock performance nor global optimality is guaranteed.

Construct candidate orders by grouping phase members in descending phase weight
(name breaks ties), additionally trying each phase first to account for shared
blocks. Keep original order inside each group, append unobserved blocks in
original order, and pin entry #0. Accept only a strict improvement over the
original objective. The existing aggregate edge planner remains the fallback for
functions with no phase membership.

### Observable behavior

- Given three interleaved phase working sets, when the linker receives their
  memberships, then it packs each set into fewer estimated pages.
- Given conflicting memberships of a shared entry, when their weights change,
  then the more important phase wins the placement trade-off.
- Given no phase data or no improvement, when planning runs, then the existing
  fallback or original order is retained respectively.
- Given invalid phase data or a stale block in a known function, when supplied
  or planned, then it is rejected rather than silently misattributed.
- Given a new block order, when O0276 rewrites it, then exports and block bytes
  retain their semantic identities.

### Reference

Independent implementation of the objective above; no external implementation
code or dependencies. Background: Pettis and Hansen,
[Profile Guided Code Positioning](https://doi.org/10.1145/989393.989433);
phase-specific membership is supplied explicitly rather than inferred.
