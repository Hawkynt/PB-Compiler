# O0390 — Superblock formation by side-entry duplication

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Layout + mid-end |
| **Source** | `Ir/Passes/SuperblockFormation.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Gate** | Optimizing SPEED, final one-shot sweep |
| **Verified by** | `SuperblockFormationTests`, `BackendDialectDifferentialTests`, `OptimizeSpeedCorpusTests`, `tests/diff/O0390.BAS` |
| **Related** | [O0106](O0106-trace-formation.md), [O0389](O0389-hot-trace-layout.md), [O0392](O0392-hot-code-duplication.md) |

## The idea

A trace with **side entries** — blocks reachable from outside it — cannot be
treated as a single unit: an optimization valid along the trace may be invalid
for a path that jumps into the middle. Duplicating the entered blocks gives the
trace a single entry (a *superblock*), after which scheduling, register
allocation and value propagation may treat it as straight-line code.

## What it needs

- A duplication budget: this trades code size for optimization scope, and it is
  the classic way to make a hot path fast at the cost of a colder copy.
- Correct CFG maintenance — every duplicated block's successors and phi inputs
  belong to its own copy ([O0107](O0107-branch-folding-through-phi.md) has the
  same obligation).
- It is the enabling transform for
  [O0389](O0389-hot-trace-layout.md) whenever the hot path is entered from more
  than one place, which in loop-heavy code is most of the time.

## Implementation contract

- **Must:** form a single-entry trace by copying a bounded forward suffix of
  a join onto one unconditional incoming edge. Keep the original suffix for
  all other entries, retain every exit and preserve the order of effects.
- **Must:** specialize copied entry and interior phis to the corresponding
  predecessor, expand exit phis with mapped values, and reject any direct
  escaping SSA definition that cannot be repaired locally.
- **Must:** exclude address-taken blocks, indirect transfers, source-empty
  loop headers, allocation sites, error handlers, inline assembly and
  backward edges. Never duplicate a loop header or a cyclic suffix.
- **Must:** cap growth at 16 IR instructions and four blocks per function
  invocation; run once at the final optimizing SPEED boundary, not in the
  fixpoint or SIZE/faithful pipelines.
- **Should:** select a deterministic forward trace using physical order as a
  static preference until production block-edge profiles are available.
  Prefer the longest legal suffix within the budget. Without measured edge
  frequencies, the production SPEED sweep requires at least two copied
  blocks and a further side entry into the interior of that suffix. A lone
  shared block is not evidence of a profitable trace; leave it to O0392.
  The explicit structural transform can still copy a single block.
- **Could:** use observed edge weights in future cross-function trace selection.
- **Won't:** schedule across side exits, speculate effects, or implement a
  general multi-exit SSA updater in this pass.

### Observable behavior

Given a join with two forward predecessors and a small executable suffix,
when the pass runs, then one predecessor reaches a private copy and the
other still reaches the original. Given predecessor-specific phi values and
exit phis, each path receives its own value and the verifier accepts the
result. Given an unsupported escape, a back edge, an opaque transfer or a
suffix exceeding the budget, the pass leaves that candidate alone.
Given a lone shared block (including a reconverged bit-test or shared return),
when the unprofiled production SPEED sweep runs, then it leaves the block
shared; given consecutive joins with an interior side entry, it can form
one private multi-block trace.
A unique continuation with a single original predecessor can instead merge
escaping definitions using one phi per escaping value (charged to the budget).

The shared vintage-oracle fixture runs in every available dialect battery with
`--no-optimize` and `--optimize -OZF`, comparing the complete result file with
that dialect's original compiler or interpreter. Missing or unusable oracle
toolchains are reported as skipped by the existing harness.

### References

Independent implementation using the repository's `IrCloner` and CFG/SSA
model. Algorithm background: Hwu et al., *The superblock: An effective
technique for VLIW and superscalar compilation*, Journal of Supercomputing
7 (1993), 229–248; LLVM's
[TailDuplicator interface](https://llvm.org/doxygen/classllvm_1_1TailDuplicator.html)
(Apache-2.0 WITH LLVM-exception), for the CFG/phi maintenance obligations.
No external implementation code or dependencies are incorporated.
