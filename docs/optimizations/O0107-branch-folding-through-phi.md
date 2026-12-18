# O0107 — Branch folding through phi

| | |
|---|---|
| **Status** | ✅ Implemented — scalar expression folding, edge splitting and bounded join duplication; full oracle verification pending |
| **Stage** | SSA mid-end |
| **Source** | `PowerBasic.Compiler/Ir/Passes/SimplifyCfg.cs`, `SimplifyCfg.PhiThreading.cs` |
| **Tests** | `SimplifyCfgPhiThreadingTests`, `PhiBranchFoldingTests`, `SimplifyCfgTests`, `BackendDialectDifferentialTests`, `tests/diff/O0107.BAS` |
| **Related** | [O0017](O0017-sccp.md), [O0045](O0045-ir-correlated-value-propagation.md), [O0106](O0106-trace-formation.md) |

## The idea

When a join branches on a phi or a scalar expression of its phis, the
outcome can be known on an individual incoming edge even when SCCP cannot
prove a single constant for the entire join. Thread only the proven edge;
unknown predecessors retain the original branch.

## Requirements

- **Must:** Substitute all leading phi operands simultaneously for the incoming
  predecessor, then evaluate scalar arithmetic, comparisons, casts and selects
  in execution order. Use the existing IR constant folder and preserve any
  operation it cannot fold (including potentially trapping signed division or
  remainder); never infer a branch outcome from an unknown value.
- **Must:** Redirect unconditional, conditional and switch predecessor edges.
  If a predecessor already reaches the chosen successor, use a distinct edge
  block so the successor phi can distinguish the two incoming values. For
  conditional/switch predecessors, execute copied work only on the chosen edge.
- **Must:** Translate successor phi operands, preserve other incoming edges,
  and remove the old predecessor from every join phi. Direct uses in a successor
  with only the join as predecessor may be repaired by a new phi there.
  Decline more general escaping SSA values, indirect jumps, addressed joins
  and loop-header/back-edge shapes instead of guessing at their semantics.
- **Should:** Thread without duplicating executable instructions whenever
  possible. A proven edge may retain up to four scalar instructions, with a
  total growth budget of sixteen copied instructions or edge blocks per
  invocation. No instruction duplication or extra edge blocks in size mode.
- **Could:** Consult trace frequency and target costs when O0106 exists.
- **Won't:** Speculate memory operations, calls or allocation; introduce
  a new value lattice or general SSA reconstruction.

The independent implementation uses the existing IR semantics and follows the
general jump-threading model described in the
[LLVM pass documentation](https://llvm.org/docs/Passes.html#jump-threading-jump-threading).
No external implementation code or dependencies are imported.

## Observable behavior

- Given a phi of distinct constants and a comparison/arithmetic chain, when
  CFG simplification runs, then proven predecessors bypass the test and
  successor phi values agree with the original incoming edge.
- Given a critical edge whose predecessor also reaches the selected successor,
  when the edge is threaded, then the original alternative remains distinct.
- Given a small join with nonconstant scalar work, when a branch is decided,
  then that work still executes exactly on the threaded path.
- Given an unknown condition, an unsupported instruction, an escaping value,
  a loop, or a duplication exceeding the budget, when the pass runs, then the
  unsupported path remains intact and SSA verifies.
- Given a BASIC program compiled with either optimizer mode, when its output
  is compared with the dialect oracle, then observable output is byte-identical.

## Validation

The structural tests verify SSA after threading and cover constant expressions,
critical/parallel switch edges, unknown paths, direct uses, the duplication
boundary, calls, and potential division traps. The existing loop regression
continues to require intact loop-carried state. The all-dialect execution test
compares the two optimizer modes, and the differential fixture exercises the
historical PB35/PB36 oracle battery. Full external-oracle verification remains
a CI gate; trace-frequency integration awaits O0106.
