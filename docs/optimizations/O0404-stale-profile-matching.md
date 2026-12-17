# O0404 — Stale profile matching

| | |
|---|---|
| **Status** | ✅ Implemented for IR and PBU2 sampled profile ingestion — conservative procedure-level structural matching, fallback and staleness reporting |
| **Stage** | Profile ingestion |
| **Source** | `Ir/Profiling/IrProfile.Matching.cs`, `Ir/Profiling/IrProfile.cs`, `Emit/PostLinkProfileMatcher.cs`, `Emit/Linker.cs` |
| **Verified by** | `StaleProfileMatchingTests`, `PostLinkLayoutTests` |
| **Related** | [O0268](O0268-profile-collection.md), [O0405](O0405-sample-based-reordering.md), [O0360](O0360-basic-block-fragments.md) |

## The idea

A profile is collected from one build and used by the next. In between, the
source changes. Without a matching strategy the profile becomes worthless after
the first edit — which is the practical reason PGO goes unused in most projects
that adopt it.

Mapping counts from an older build onto a changed one requires **stable
identities**: a procedure name plus a structural block index survives an edit
elsewhere in the file, where a byte offset does not.

## What it needs

- Structural IDs assigned at code generation and preserved through every pass
  ([O0360](O0360-basic-block-fragments.md)) — the same requirement the layout
  family has.
- A matching policy for the blocks that genuinely changed: inherit from the
  enclosing procedure, or fall back to the static estimate
  ([O0104](O0104-block-placement.md)) rather than to zero, since "no data" and
  "never executed" are very different claims.
- A staleness report, so a profile that no longer matches is visible rather than
  silently degrading the build.

## Requirements and acceptance

**Must:** reuse the O0268 function-local block IDs and O0360 fragment IDs,
never absolute addresses or physical block positions. Compare procedure
structure before reusing a counter: an ID by itself is not evidence that
the site survived a rebuild. A missing or unverified observation stays
absent (static fallback); an explicitly measured zero stays present.
Report retained and discarded block, edge and call counters and current
blocks without observations. Matching must not mutate the source profile,
IR or code.

**Should:** persist IR structural fingerprints alongside the existing
versioned counters; use the same matching policy for sampled linker
profiles. Match independent procedures independently. Compare at the
same representation stage and optimizer configuration.

**Could:** salvage individual blocks inside a structurally changed procedure
using finer source anchors, or infer counts from its entry.

**Won't:** fuzzy matching, runtime collection, CLI plumbing, or changes to
optimization legality in this pass.

### Contract

- IR: capture structure with `IrProfile.CreateFor(module)` before recording
  observations, persist it with the counters, and ingest via
  `IrModule.UseProfile(profile)` before optimizing. The deterministic
  function fingerprint incorporates the entry identity, block IDs and the
  rendered IR in ID order, not physical order. A changed procedure is
  conservatively declined as a whole; unrelated functions remain eligible.
  Direct calls must still have the same ordinal and callee, and edges must
  still exist. Version-1 files without structural metadata remain readable
  but cannot establish cross-build identity. Explicit same-build assignment
  of raw counters remains supported. Merging structurally captured profiles
  requires identical manifests; raw profiles retain their existing merge.
- Post-link: the linker records procedure fingerprints from the original PBU
  fragments, independent of final image offsets and fragment ordering.
  They include the CFG, control kind, condition, body bytes and body length;
  relocatable fields are normalized so moving a procedure does not alone
  invalidate it. Sample attribution retains this manifest and the next link
  matches it before layout. Ambiguous procedure identities are not reused.
  Manually supplied raw linker profiles retain strict same-build validation.
- Staleness reports count observations (not weighted executions).
  An absent observation is not converted into a zero counter. The original
  static layout/heuristics remain in charge for declined procedures.

### Given / When / Then

- Given a profile and a rebuild that edits an unrelated procedure, when
  matching, then unchanged procedure counters (including zero) survive and
  changed/removed procedure counters are reported and discarded.
- Given a new block that reuses an old numeric identity in a changed
  procedure, when matching, then no stale heat is attached to it.
- Given a profile saved and reloaded, when ingesting it into a matching
  module, then block, edge and call observations retain their identities.
- Given a sampled baseline and a changed PBU, when linking again, then
  stale edges cannot abort the link and declined procedures keep their
  original layout.
- Given an unverifiable legacy profile, when explicitly matching across
  builds, then its counters are unknown rather than measured zero.

### References

The repository's O0268/O0360 identity contracts are authoritative. LLVM's
[SampleProfileMatcher](https://llvm.org/doxygen/SampleProfileMatcher_8h_source.html)
and GCC's [coverage mismatch diagnostics](https://gcc.gnu.org/onlinedocs/gcc/Warning-Options.html)
illustrate structural matching and visible staleness. The implementation is
original managed code; no external implementation code or dependency is reused.

## Usage and limits

The returned `ProfileMatchReport` identifies retained and discarded counts
per counter kind and the number of unprofiled current blocks. The linker
exposes it as `ProfileMatchReport`; the executable generator exposes it as
`PostLinkProfileMatchReport`. A captured sampled profile is matched before
any layout rewrite; an ambiguous procedure is excluded from attribution.

This is deliberately a structural heuristic, not a proof of source identity.
Changes that leave the rendered IR or normalized machine representation
unchanged (for example a changed referenced data value) can change execution
frequencies without changing the fingerprint. No profile count can establish
optimization legality. Fine-grained recovery within a changed procedure and
collection/CLI support remain separate work.
