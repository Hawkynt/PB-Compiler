# O0362 — Temporal function clustering

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | `Emit/TemporalFunctionClustering.cs`, `Emit/PostLinkLayout.cs`, `Emit/Linker.cs` |
| **Verified by** | `TemporalFunctionClusteringTests` (placement, relocation, execution, dialect/mode output comparison) |
| **Stage** | Linker layout |
| **Related** | [O0361](O0361-weighted-call-graph-clustering.md), [O0370](O0370-startup-code-clustering.md), [O0373](O0373-phase-aware-layout.md) |

## The idea

Procedures that execute **during the same time window** belong together, even
when neither calls the other. Two independent helpers used by the same phase of
the program share a page; a caller and a callee used in different phases do not,
despite the call edge.

This is what BBT-class tools measure that a call graph alone misses.

## What it needs

- A profile with **timestamps or phase markers**, not just counts
  ([O0268](O0268-profile-collection.md)) — the extra dimension is the whole
  point.
- A clustering metric over co-occurrence windows rather than over edges.
- It composes with, rather than replaces,
  [O0361](O0361-weighted-call-graph-clustering.md): call weight and temporal
  affinity are two terms of one placement objective.

## Placement contract

- **Must:** accept explicit, independent observation windows via
  `PostLinkProfile.AddFunctionWindow`. Each window is a set of ordinal function
  identities (unit name and procedure name); repeated observations within it
  count once. Each unordered pair gains one unit of affinity per window.
  `AddFunctionCallCount` contributes an additional symmetric call-weight term
  (saturating unsigned 64-bit addition). Counts alone are not temporal evidence.
- **Must:** plan a deterministic permutation of whole O0360 function regions
  within each contiguous run in a non-foreign PBU. Opaque bytes, unit ordering
  and the first function of each run stay pinned. Use original order to break
  ties; greedily append the strongest remaining neighbor, otherwise the first
  remaining function. Accept only a strict improvement in summed adjacent
  affinity over the original order; without matching temporal pairs keep
  the original order. Ignore missing/stale function identities.
- **Must:** perform the temporal move after O0276 block layout and before
  linker base assignment. Remap exports, fragments, absolute and relative
  relocation sites and targets through the existing rewriter; preserve data,
  imports, unit size and entry address. If a retained short relative transfer
  would no longer fit, keep the original function order.
- **Should:** accept windows of address samples from a previous linked image
  using its fragment map; ignore opaque samples and reject out-of-range ones.
- **Could:** use size-aware page packing in a later optimization.
- **Won't:** infer time windows from aggregate counts, add runtime instrumentation,
  change the PBU format or move procedures across opaque regions or unit boundaries.

### Observable behavior

- Given independent procedures A and C in repeated common windows and B between
  them, when linked with the profile, then A and C become neighbors while
  resolved addresses and executable behavior remain correct.
- Given a competing call weight, when it outweighs temporal affinity, then the
  combined objective selects the stronger adjacency.
- Given no matching co-occurrence, ties or an unsafe short transfer, when linked,
  then the original order is retained.
- Given a previous image, when instruction-pointer windows are attributed,
  then the resulting profile uses stable identities rather than old addresses.

### Reference

LLVM's [temporal profiling RFC](https://discourse.llvm.org/t/rfc-temporal-profiling-extension-for-irpgo/68068)
motivates independent temporal traces for placement. The local adjacency heuristic
is an original implementation for the existing PBU relocation model, not a port
of LLVM's Apache-2.0-with-LLVM-exception balanced partitioner.
