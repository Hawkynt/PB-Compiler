# O0140 — Load hoisting and store sinking

| | |
|---|---|
| **Status** | ✅ Implemented — bounded non-speculative RAM motion |
| **Source** | `Ir/Passes/LoadStoreMotion.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Verified by** | `LoadStoreMotionTests`, `IrPassManagerTests`, `OptimizeSpeedCorpusTests`, `BackendDialectDifferentialTests` |
| **Stage** | Mid-end / scheduler |
| **Related** | [O0060](O0060-memory-ssa.md), [O0038](O0038-instruction-scheduling.md), [O0173](O0173-speculative-load-hoisting.md) |
| **Split into** | [O0253](O0253-store-sinking.md) |

## The idea

Move a load **earlier** so its latency overlaps independent work, and a store
**later** so it does not stall the instructions behind it. Both are only legal
across memory operations that provably cannot alias — which is why this waits on
[O0060](O0060-memory-ssa.md).

The scheduler already does this *within* a window over recorded instructions
([O0038](O0038-instruction-scheduling.md)); what is missing is motion across
statement and block boundaries, where the alias question actually has to be
answered.

## Applies to

```basic
DIM i%, a%(0 TO 99), b%(0 TO 99), t%
FOR i% = 0 TO 99
  b%(i%) = t% * 3            ' store
  t% = a%(i%)                ' load, independent of the store above
NEXT
```

## Contract

- **Must:** reorder a store followed by a load when their byte ranges are proven
  disjoint and both accesses are ordinary, in-bounds integer RAM accesses.
  Preserve the number of accesses, SSA def/use ordering and CFG topology.
- **Must:** stop at calls, inline assembly, device memory, unknown pointer roots,
  unknown widths, possible overlap, trapping operations, and address-taken
  control flow. Do not optimize error-handler functions.
- **Should:** move across a short run of non-trapping integer/address computations
  and across a straight-line block edge (unconditional branch, sole predecessor,
  not a back edge). Prefer hoisting the load if its address is already available;
  otherwise sink the store past the load. Never speculate an access onto a new path.
- **Could:** use range facts to prove bounded dynamic array indices (implemented for one dynamic GEP).
- **Won't:** speculate through branches, merge conditional stores, or sink stores
  out of loops; those are O0173 and O0253. No new runtime or dependency.

The cost policy is speed-only, with a small instruction window to limit changes
in live ranges. Size and faithful pipelines retain their original ordering.
Use the shared width-aware alias analysis and pointer identity; a local explicit
memory-dependence scan is sufficient for a straight-line window and avoids
consulting a stale MemorySSA graph after an instruction moves. Invalidate
instruction-order-dependent analyses after mutation.

## Behaviour (Given / When / Then)

| Given | When | Then |
|---|---|---|
| Distinct ordinary RAM cells | Run memory motion | Load precedes store; both remain |
| Disjoint byte ranges of one object | Run memory motion | Accesses can exchange order |
| An intervening safe address calculation | Run memory motion | Load hoists if available; otherwise store sinks |
| A sole-predecessor straight-line edge | Run memory motion | Accesses exchange order without changing CFG |
| Same or overlapping byte ranges, unknown pointer or out-of-bounds offset | Run memory motion | Original order remains |
| A call, trap, device operation or conditional edge | Run memory motion | Original order remains |
| A second invocation | Run memory motion | Already scheduled pair does not move again |

## Reference model

[LLVM alias analysis](https://llvm.org/docs/AliasAnalysis.html) and
[MemorySSA](https://llvm.org/docs/MemorySSA.html) describe the separation of
memory dependence and execution safety. This is an independent implementation
using PB-Compiler's own IR and analyses, not a port of LLVM implementation code.
