# O0374 — Hot page packing

| | |
|---|---|
| **Status** | ✅ Implemented for profiled O0360 fragments with explicit paged-host geometry |
| **Source** | `Emit/HotPagePacking.cs`, `Emit/Linker.cs`, `CodeGen/CodeGenerator.PostLinkProfile.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Emit/HotPagePackingTests.cs` |
| **Stage** | Layout |
| **Related** | [O0375](O0375-working-set-minimization.md), [O0371](O0371-steady-state-clustering.md), [O0400](O0400-page-boundary-outlining.md) |

## The idea

Pack the hottest code **densely** into as few virtual-memory pages as possible.
Density, not order: two hot blocks separated by a cold one occupy two pages'
worth of residency even though they are adjacent in the listing.

This is the objective BBT was built around — optimizing the working-set size of
a paged application — and it remains what sample-based PGO aims at today.

## What it needs

- Block counts and placeable fragments
  ([O0360](O0360-basic-block-fragments.md)).
- The page size from the target model — and the honest note that **real-mode DOS
  does not page at all**: on an 8086 the equivalent objective is minimizing code
  bytes fetched and taken transfers, which is
  [O0365](O0365-maximum-weighted-fallthrough.md). Page packing becomes real from
  the 386 era onward, under a memory manager or a protected-mode host.

## Requirements (MoSCoW)

- **Must:** operate on O0360 relocatable fragments and stable block counts,
  after O0276 and before final fixups. Require an explicit paged-host model
  (power-of-two page size in bytes and code-image start offset within a page).
  Without it the existing DOS layout is unchanged, even on a 386.
- **Must:** preserve each function's entry, membership and control flow; reuse
  O0382 rewriting/relaxation and retain opaque regions and unit order.
- **Must:** measure actual rewritten byte ranges, including terminal branches,
  across the whole participating image with the linker's word alignment.
  Each nonempty sampled block contributes its count to every page it touches.
  The cost is the sum of the maximum block count on each page (equivalently,
  the integral of page counts over all positive heat thresholds). Use exact
  wide arithmetic; a zero-count block contributes nothing.
- **Should:** try a stable decreasing-block-count order after the fixed entry
  for each function. Accept only strictly lower image cost, with no change on
  ties or when the rewriter cannot safely relocate the candidate. Keep the
  previous O0276 layout otherwise.
- **Could:** consider further permutations or inter-function placement later.
- **Won't:** infer paging from CPU flags, insert page padding, move opaque code,
  claim a globally optimal packing, or estimate measured page faults.

## Observable behaviour

- Given hot fragments separated by a page of cold code, when linking with a
  paged-host model and block counts, then their actual linked ranges occupy
  fewer hot pages, with valid regenerated branches and unchanged entry.
- Given the same profile without a page model, or a model for which the
  candidate has equal cost, when linking, then the original layout is retained.
- Given no positive block counts, when linking, then packing is a no-op.
- Given a malformed page size or code-image offset, when configuring the model,
  then it is rejected before linking.

## References

- [Microsoft profile-guided optimizations](https://learn.microsoft.com/en-us/cpp/build/profile-guided-optimizations):
  page locality as a basic-block optimization objective.
- [Intel 80386 Programmer's Reference Manual, section 5.2](https://www.ardent-tool.com/CPU/docs/Intel/386/manuals/prref386/s05_02.htm):
  4 KiB base pages when paging is enabled; section 14.1 describes real-address mode.

Original implementation of the stated cost and heuristic, using the existing
LGPL fragment rewriter. No external implementation code or dependency is used.
