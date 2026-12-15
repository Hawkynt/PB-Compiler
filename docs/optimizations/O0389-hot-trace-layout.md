# O0389 — Cross-function hot-trace layout

| | |
|---|---|
| **Status** | ✅ Measured intra-unit direct-call hot traces; return-edge and cross-unit layout remain separate extensions |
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
- Given nested direct calls spanning three procedures, when the measured call
  edges form one hot chain, then both CALL displacements and both caller
  continuations remain valid after interleaving their blocks.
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

## Implementation

The linker invokes the cross-function trace planner after library extraction
and before assigning unit bases. For contiguous routed ranges it temporarily
uses region-local IDs to share the O0276 chain planner and branch rewriter.
Only the planning graph contains measured call edges; the machine terminal
control retains the original local CFG. After rewriting, original block
identities and successors are restored in the published fragment map.

Without explicit cross-function call counts, ordinary O0276 layout remains
unchanged. Cross-unit observations are not used; the PBU2 format currently
keeps relocation and placement unit-local. Cross-function return observations
and layout-aware inlining require additional metadata/decisions and are not
implemented here. The dialect oracle matrix is still required for validation.
