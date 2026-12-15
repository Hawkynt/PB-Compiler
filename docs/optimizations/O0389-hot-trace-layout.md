# O0389 — Cross-function hot-trace layout

| | |
|---|---|
| **Status** | ⬜ Planned |
| **Stage** | Layout |
| **Source** | `Emit/CrossFunctionHotTraceLayout.cs`, `Emit/PostLinkLayout.cs`, `Emit/Linker.cs` |
| **Tests** | `Emit/CrossFunctionHotTraceLayoutTests.cs` |
| **Related** | [O0106](O0106-trace-formation.md), [O0364](O0364-hot-path-block-chaining.md), [O0363](O0363-interprocedural-block-placement.md) |

## The idea

Construct long, mostly branch-free traces **across several procedures** — the
sequence of blocks a typical execution actually walks, laid out contiguously
regardless of which procedure each block came from.

Where [O0106](O0106-trace-formation.md) forms traces to give the *scheduler* a
longer straight line, this forms them to give the *fetch unit* one.

## What it needs

- Interprocedural block placement
  ([O0363](O0363-interprocedural-block-placement.md)) and block-level edge
  counts.
- Inlining decisions taken **with** the trace in mind
  ([O0401](O0401-layout-aware-inlining.md)): a trace that crosses a call
  boundary often wants that call inlined, and the two decisions are usually made
  in ignorance of each other.
- Side entries into the trace break it; duplicating them is
  [O0390](O0390-superblock-side-entry.md).

## Contract

- **Must:** with an explicit positive cross-procedure edge count for a direct
  intra-unit CALL from a mapped block to a mapped entry, form a weighted trace
  using both that edge and local CFG edges. Use stable function/block identities;
  block numbers alone are not unique.
- **Must:** preserve CALL/RET, entry addresses through relocation, CFG successors,
  exports, absolute and relative fixups, and fragment identities. A physical
  adjacency across a call is a locality benefit, not a replacement for the CALL.
- **Must:** keep opaque gaps and unit boundaries fixed as barriers; pin the
  first block in each contiguous region. Never move a block twice or duplicate
  it. Accept a candidate only if its weighted adjacency improves strictly.
- **Must:** preserve existing per-function behavior without cross-function
  evidence; reject a same-unit cross edge that does not name a recorded direct
  call. Do not invent cross-call counts from point samples.
- **Should:** keep deterministic order for tied counts and prefer high-weight
  chains, reusing O0276's chain planner and branch rewriter.
- **Could:** use explicit return-continuation edges when the format can identify
  returns and call-site continuations unambiguously.
- **Won't:** inline, duplicate side entries, split opaque fragments, move blocks
  between PBU units or replace CALL/RET with fall-through in this pass.

## Observable behavior

- Given two contiguous routed procedures with a cold caller block between the
  call site and the callee, when a measured call edge dominates local edges,
  then the callee's hot trace follows the call site in the linked image and the
  original CALL and its continuation still resolve correctly.
- Given no cross-procedure evidence, or an opaque gap, when linking with a
  profile, then only ordinary per-procedure layout is allowed.
- Given overlapping IDs in different procedures or a nonexistent cross edge,
  when planning, then identities remain distinct and invalid same-unit edges
  are rejected.
- Given a layout that cannot retain a short relative transfer, when rewriting,
  then decline cross-function movement rather than emit incorrect bytes.

The chain heuristic follows Pettis and Hansen, *Profile Guided Code Positioning*
(PLDI 1990, https://doi.org/10.1145/989393.989433). Propeller's use of
interprocedural basic-block sections provides the architectural reference
(https://research.google/pubs/propeller-a-profile-guided-relinking-optimizer-for-warehouse-scale-applications/).
Only the published ideas are used; implementation reuses the repository's
LGPL-3.0-or-later code without importing external source or dependencies.
