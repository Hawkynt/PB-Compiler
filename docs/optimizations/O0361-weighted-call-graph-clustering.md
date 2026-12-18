# O0361 — Weighted call-graph function clustering

| | |
|---|---|
| **Status** | ✅ Implemented for contiguous, fragment-aware x86-16 procedures within a PBU2 unit |
| **Stage** | Linker layout |
| **Source** | `Emit/PostLinkLayout.FunctionClustering.cs`, `Emit/PostLinkLayout.cs`, `Emit/Linker.cs`, `CodeGen/CodeGenerator.Units.cs` |
| **Gate** | `--optimize` for linked images; `Linker.UseFunctionClustering` for standalone linker callers |
| **Verified by** | `WeightedCallGraphClusteringTests` (static/observed weights, relocation, ties, overflow, disabled gate, opaque and short-transfer barriers) |
| **Related** | [O0360](O0360-basic-block-fragments.md), [O0268](O0268-profile-collection.md), [O0362](O0362-temporal-function-clustering.md) |

## The idea

Build a call graph weighted by observed transitions and place procedures that
frequently call one another **adjacent** in the image. This is the first and
cheapest layout decision, and on a paged target it is the one that shrinks the
working set most.

## What it needs

- Call-edge counts ([O0268](O0268-profile-collection.md)) and placeable
  fragments ([O0360](O0360-basic-block-fragments.md)).
- A clustering algorithm over the weighted graph — the classic
  Pettis-Hansen greedy edge merge is sufficient and cheap.
- Without a profile, the static approximation is call depth plus loop nesting,
  which is what [O0104](O0104-block-placement.md) infers.

## Requirements and behavior

- **Must:** order complete, contiguous PBU2 procedures by weighted direct-call
  affinity before final relocation. Only procedures in the same contiguous run
  within a unit may move; the first procedure in each run is anchored. Opaque
  bytes, unit/data order, entry address, and procedure-internal order are preserved.
- **Must:** consume O0268 direct-call counters, summed by caller/callee; explicit
  zero is cold, missing observations use the static estimate. Ignore stale
  pairs not present in the current direct-call graph.
- **Must:** aggregate both directions, prefer the strongest edges first, break
  ties by original physical order, and accept a candidate only if its total
  adjacent-pair weight strictly improves. Preserve all code references and
  decline runs with short relative transfers crossing procedure boundaries.
- **Should:** without a profile, weight each direct call by estimated nesting
  of backward CFG edges and minimum call depth from graph roots. Recursive
  components without a root use depth zero.
- **Could:** extend affinity across unit boundaries once cross-unit fragment
  placement exists.
- **Won't:** move opaque or foreign code or change the object format.

Given three movable procedures A, B and C in that order, when A's strongest
call affinity is C, then A and C become adjacent and the linked CALL, exports
and absolute code references resolve to the moved locations. Given equal or
zero benefit, an opaque gap, or an unsafe short transfer, then the original
layout is retained. Given an explicit profile count of zero, then a static
estimate does not override it.

The linker path is gated by optimization; callers of the standalone linker
can opt in explicitly. The existing direct executable/COM emission path
does not use this linker. This is a conservative Pettis-Hansen-style greedy
chain merge, derived from the algorithm description in
[Pettis and Hansen, Profile Guided Code Positioning (PLDI 1990)](https://doi.org/10.1145/93542.93550)
and the existing O0276 chain placement; no external implementation code is reused.
