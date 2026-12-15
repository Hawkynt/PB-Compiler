# O0173 — Speculative load hoisting

| | |
|---|---|
| **Status** | ✅ Implemented — static no-fault and non-alias proof |
| **Stage** | Mid-end / scheduler |
| **Source** | `Ir/Passes/SpeculativeLoadHoisting.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Verified by** | `SpeculativeLoadHoistingTests`, `BackendDialectDifferentialTests`, `tests/diff/**/LOADHOIS.BAS`, `tests/diff/LOADBND.BAS` |
| **Related** | [O0140](O0140-load-store-motion.md), [O0060](O0060-memory-ssa.md), [O0152](O0152-vector-alias-versioning.md) |

## Contract

Hoist an ordinary load from a conditional successor into its branching
predecessor when executing the load on either edge is safe. The value on the
original edge must be unchanged: a no-fault proof does **not** substitute for
an alias proof when moving past a store.

### Must

- Only consider a single-predecessor conditional arm and its leading load
  (optionally preceded by its address calculation and independent stores).
  Keep the stores and all other effects conditional.
- Prove the complete typed access lies in ordinary, live storage at the
  destination. Accept typed integer globals with zero-initialized storage
  and entry allocas whose exact SSA address has an explicit reaching store at
  the destination and whose address does not escape. For arrays, accept a
  direct element GEP (or a byte GEP with constant aligned offset or a
  proven index scaled by the element width) only when the index is available and its whole range
  at the predecessor is within the declared element count. Restrict storage
  to a conservative near-segment size. Do not infer safety from real-mode
  hardware's lack of page faults.
- Require the pointer and index to dominate the destination (or move the
  single proven-safe GEP with the load). Never use a fact that is true only
  on the original conditional edge.
- Cross only ordinary stores proven disjoint by the existing width-aware
  alias analysis. Do not cross opaque operations, checks, device accesses,
  or possible clobbers. Leave the branch, stores, and error checks in their
  original order. Skip functions with hidden control-flow edges.
- Run in the optimizing middle end, before existing if-conversion; never
  run in the faithful legalization pipeline. No new dependency.

### Should

Enable the existing if-conversion pass to turn load-only diamonds into selects
when their remaining arms are empty. Preserve SSA validity and converge on
repeated runs.

### Could / won't

Runtime alias versioning belongs to [O0152](O0152-vector-alias-versioning.md).
This implementation uses the static no-fault alternative. Unknown pointers,
dynamic/far/AT storage, unproved bounds, other address expressions, and
may-alias stores retain their original ordering; no recovery path is emitted.

## Observable behaviour

- Given a conditional load of an in-bounds ordinary array element, when its
  index is available and bounded before the branch, then the load executes
  before the branch and its original users still receive the same value.
- Given a load preceded by a disjoint store, when hoisted, then only the
  load moves; the store stays on its original edge.
- Given an unknown or out-of-bounds index, an opaque/device pointer, a
  may-alias store, or a bounds fact established only by the branch, when
  optimized, then the load stays conditional.
- Given a load-only diamond, when the hoist and if-conversion run, then the
  selected result remains correct without a conditional branch.

## Reference model

LLVM's [load analysis contract](https://llvm.org/doxygen/Loads_8h_source.html)
distinguishes dereferenceability/alignment from whether speculation must be
suppressed. The PB implementation uses its own object, range and alias
analyses; no external implementation code is reused (LLVM is Apache-2.0
with LLVM exceptions).
