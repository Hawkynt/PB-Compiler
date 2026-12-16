# O0403 — Scenario-weighted layout

| | |
|---|---|
| **Status** | ✅ Implemented for fragment-aware linked images |
| **Source** | `Emit/ScenarioLayoutProfile.cs`, `Emit/ScenarioLayout.cs`, `Emit/Linker.cs`, `CodeGen/CodeGenerator.PostLinkProfile.cs` |
| **Verified by** | `ScenarioLayoutTests` (weighted selection, per-workload regressions, tie retention, page coverage, persistence and invalid inputs) |
| **Stage** | Layout |
| **Related** | [O0373](O0373-phase-aware-layout.md), [O0268](O0268-profile-collection.md), [O0406](O0406-layout-assertion-battery.md) |

## The idea

Optimizing for **one** profiling run produces a layout that is excellent for
that run and arbitrary for everything else. Combining several representative
profiles with explicit weights — an interactive session, a batch conversion, a
short invocation — produces a layout that is good across the workloads the
program actually has.

## What it needs

- A profile format that can carry several named scenarios with weights
  ([O0268](O0268-profile-collection.md)).
- A combined objective: the placement search minimizes the **weighted sum** of
  per-scenario working sets ([O0375](O0375-working-set-minimization.md)) rather
  than one of them.
- The honesty to report per-scenario results separately as well, since a
  weighted average can hide a scenario that got much worse
  ([O0406](O0406-layout-assertion-battery.md)).

## Contract

**Must:** accept a versioned collection of uniquely named scenarios with positive
integer weights and O0276/O0405 post-link block identities; preserve each scenario rather
than merging its counters. A nonzero block count means its complete emitted
fragment is touched. Count distinct code pages (image-relative, default 4096
bytes, configurable positive size), including every page crossed by a fragment.
The objective is the exact sum of weight × distinct pages, not weighted block
counts. Unknown block identities and opaque code do not contribute.

**Must:** after unit selection, compare actual rewritten candidate fragment maps,
including branch relaxation and word-aligned unit bases. Keep the entry first
and preserve all control flow, imports, exports and fixups through O0276's
rewriter. Never accept an increase or a tie in the combined objective. Report
each scenario's original and final page count, even when it regresses.

**Should:** use a deterministic bounded heuristic: one sweep over functions,
trying stable hot-first orders for each scenario and for weighted block presence
across all scenarios, plus adjacent non-entry swaps. Retain the best strictly
improving candidate for each function; reject candidates that cannot be safely
rewritten. This is not a guarantee of a global optimum.

**Could:** use trace-level instruction coverage and richer search in future.
**Won't:** add runtime sampling, CLI flags, cross-function movement or DOS
transfer-cost modeling here. The page metric is a fragment-granularity estimate,
not measured resident memory. Existing single-profile behavior is unchanged;
explicit scenario input takes precedence over it.

### Observable behavior

- Given two workloads that prefer different pages, when the heavier workload
  favors another legal order, then the combined cost falls and both page counts
  are reported (including the lighter workload's regression).
- Given no beneficial candidate, then the original bytes and order are retained.
- Given a fragment spanning pages, then every intersected page is counted once.
- Given a saved collection, then names, weights and counters survive loading;
  invalid versions, duplicate names and nonpositive weights are rejected.

The container format is `pb-layout-scenarios` version 1, with a `scenarios`
array of objects containing `name`, `weight` (unsigned 32-bit, nonzero), and
`profile` (an embedded O0268 `pb-ir-profile` object used as a serialization
container for **post-link** block and edge identities). Call counters are not
valid in this container. Scenario ordering is ordinal by name. The linker
consumes block counts only; edge counts are retained for other consumers.
The public scenario input accepts `PostLinkProfile` from O0405 sample attribution,
not an `IrProfile` from a different identity space. Training and target images
must have matching machine-block identities; structural stale-profile matching
is a separate optimization (O0404). The collection is supplied via the linker
and linked-image code generator APIs.

Reference: [LLVM profile weighting](https://llvm.org/docs/CommandGuide/llvm-profdata.html)
motivates explicit workload weights; O0375 and this contract define the
different, nonlinear page objective. No external implementation code is reused.
