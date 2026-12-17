# O0400 — Page-boundary outlining

| | |
|---|---|
| **Status** | ✅ Implemented for profiled PBU2 fragments |
| **Stage** | Layout, after O0276 placement |
| **Source** | `Emit/PageBoundaryOutlining.cs`, `Emit/PostLinkLayout.cs`, `Emit/Linker.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Emit/PageBoundaryOutliningTests.cs` |
| **Related** | [O0374](O0374-hot-page-packing.md), [O0402](O0402-layout-aware-outlining.md), [O0366](O0366-hot-cold-function-splitting.md) |

## The idea

Outline a cold fragment **specifically because** keeping it would push an
otherwise hot procedure across a page boundary. The decision is not about the
fragment's own temperature but about the *boundary* it causes — a few cold bytes
in the wrong place cost a whole extra page of working set.

## What it needs

- The layout's page map, so the pass knows where the boundaries fall — which
  means outlining must be able to run *during* or *after* placement, not only
  before it.
- A cost comparison: the outlined fragment costs a jump and its own placement,
  against one page of residency
  ([O0375](O0375-working-set-minimization.md)).
- Real-mode DOS has no pages; the equivalent DOS-era objective is keeping a hot
  procedure within one 64 KiB segment and minimizing code-fetch traffic.

## Requirements and acceptance

**Must:** run after ordinary profile-guided block placement, with the actual
word-aligned linked unit base. Use the profile's code-page size (64 KiB by
default for the real-mode segment model; an explicit 4096 for a page-aligned
paged image). This is an image-relative placement model, not an assertion that
DOS has virtual-memory pages. Without a profile, leave the existing link alone.

**Must:** keep entry block #0 and all hot blocks in their existing relative
order. A block is cold when its explicitly recorded execution count is at most
one sixteenth of the nonzero entry count; all blocks must have counts. Move cold
blocks to the function tail, maintaining their relative order and frame.
Only consider cold blocks interposed before the last hot block, and only if
the current hot span crosses a boundary. A candidate is accepted only if the
actual relaxed hot span fits entirely within one boundary region.

**Must:** use the existing PBU2 binary rewriter to rebuild jumps, preserve
successors, and remap relocations and exports. Reject a candidate that cannot be
rewritten safely, loses sampled weighted fall-through, or adds more bytes to
the unit than the interposed cold bytes removed from the hot span (or adds a
whole page of code). No new cross-segment transfers are introduced. A candidate
must also fit the remaining single-segment image budget, including alignment,
all participating code units, and their data; an otherwise valid image must
not become unlinkable because of extra branch bytes.

**Should:** process functions in address order, using each accepted rewrite's
actual lengths for subsequent decisions and subsequent aligned unit bases.

**Could:** use a calibrated target-specific residency/transfer cost model later.

**Won't:** introduce separate sections, far transfers, new profile collection,
or change ordinary unprofiled compilation. Real-mode programs already contained
in a single 64 KiB segment need no segment-boundary rewrite.

### Given / When / Then

- Given a hot procedure crossing a boundary solely because of an interposed
  cold block, when linking with an appropriate profile, then the hot fragments
  fit and both branch outcomes still reach the original bodies.
- Given an exact fit, a missing count, a hot intervening block, an oversized
  hot body, or a segment-sized boundary that is not crossed, then retain the
  original order.
- Given branch growth or lost weighted fall-through that defeats the benefit,
  then keep the ordinary layout.

### References

- Intel 80386 Programmer's Reference Manual, sections
  [5.3](https://pdos.csail.mit.edu/6.828/2009/readings/i386/s05_03.htm) and
  [14.1](https://read.seas.harvard.edu/~kohler/class/aosref/i386/s14_01.htm):
  distinction between pages and real-mode segment limits.
- [LLVM BOLT command-line reference](https://llvm.googlesource.com/llvm-project/+/refs/tags/llvmorg-20.1.4/bolt/docs/CommandLineArgumentReference.md):
  profile-guided splitting and possible code-size growth. Behavioral reference
  only; no external implementation code or dependency is used.
