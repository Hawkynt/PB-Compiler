# O0375 — Working-set minimization

| | |
|---|---|
| **Status** | ✅ Implemented for fragment-aware profiled linker layouts |
| **Source** | `Emit/PostLinkWorkingSet.cs`, `Emit/Linker.cs` |
| **Tests** | `Emit/WorkingSetMinimizationTests.cs`, `Emit/PostLinkLayoutTests.cs` |
| **Stage** | Layout |
| **Related** | [O0374](O0374-hot-page-packing.md), [O0373](O0373-phase-aware-layout.md), [O0406](O0406-layout-assertion-battery.md) |

## The idea

Minimize the number of code pages **touched during a representative workload** —
not the binary's size. The two objectives diverge: a smaller binary with its hot
code scattered touches more pages than a larger one with its hot code packed.

Stating the objective this way is what separates layout optimization from size
optimization, and it is the metric the battery should assert
([O0406](O0406-layout-assertion-battery.md)).

## Design prerequisites

- A page-touch simulation over the profile: replay the block trace against a
  candidate layout and count distinct pages.
- The placement search itself ([O0374](O0374-hot-page-packing.md)), with this as
  its cost function.
- On DOS the analogous measurable is **code bytes fetched** and **taken
  transfers**, which the same simulation can produce from the same trace.

## Contract

- **Must:** measure distinct code-image-relative pages covered by every nonempty
  fragment observed in one representative workload. A positive block count or
  positive incident edge establishes observation; zero counts do not. Count
  every page intersecting the half-open fragment range, including its emitted
  terminal control bytes. Repeated observations do not multiply page count.
- **Must:** score the original and candidate *rewritten* layouts across all
  participating units, with the linker's word alignment and actual relaxed
  branch lengths. Keep the original if the existing weighted-fallthrough
  candidate increases the page count. Try an entry-first, observed-before-
  unobserved stable partition per function; accept this packing candidate only
  for a strict reduction against the best layout so far. Equal-page layouts
  retain the existing weighted-fallthrough preference. Compare the combined
  packing candidate and individual unit substitutions; a speculative packing
  rewrite rejected by the 16-bit rewriter is skipped. No profile means no
  change. Reuse O0360's rewriter and relocation handling.
- **Must:** report estimated fetched code bytes (sum of block count times
  emitted fragment length) and taken CFG transfers (sum of observed edge
  counts whose target is not the next contiguous block in the same function).
  These are DOS proxies, not hardware measurements. Use wide accumulators.
- **Should:** allow the metric to be evaluated for another positive page size;
  the linker's default cost uses 4096-byte image-relative pages.
- **Could:** use phase-specific traces and more extensive placement search.
- **Won't:** claim a globally optimal permutation, actual DOS page faults,
  instruction-cache behavior, or time-window residency. The current profile
  contains aggregate counts, not temporal ordering. For distinct pages over
  the whole observation window, the observed-block union suffices. Opaque
  runtime code and unobserved fragments are excluded from the metric; their
  bytes still affect subsequent fragment addresses.

## Acceptance (Given / When / Then)

- Given a workload with repeated visits and fragments that straddle or end
  exactly on a page boundary, when replayed, then count the union of intersected
  pages exactly once, and report weighted bytes and non-fallthrough edges.
- Given a cold block separating observed blocks, when linking with a block-only
  profile, then pack the observed blocks into fewer pages while keeping entry,
  exports, control flow and all cold code intact.
- Given a profile-free link or a packing candidate that cannot improve page
  count, when linking, then preserve the existing layout behavior.
- Given multiple linked units, when evaluating a candidate, then include
  alignment and the shifted bases of following units in its cost.

## References

Original implementation from the repository's fragment/profile contract and
the locality objective described by [Microsoft PGO documentation](https://learn.microsoft.com/en-us/cpp/build/profile-guided-optimizations)
and [Pettis and Hansen, Profile Guided Code Positioning](https://doi.org/10.1145/989393.989433).
No external implementation code is reused; no new dependencies.
