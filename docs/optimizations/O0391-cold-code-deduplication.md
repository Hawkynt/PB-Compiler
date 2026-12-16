# O0391 — Cold-code deduplication

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | `Ir/Passes/ColdCodeDeduplication.cs`, `IrMiddleEndPipeline.Standard` |
| **Gate** | `--optimize` (all objectives) |
| **Verified by** | `ColdCodeDeduplicationTests`, `IrPassManagerTests`, `BackendDialectDifferentialTests`, `tests/diff/COLDDED.BAS` |
| **Stage** | Layout |
| **Related** | [O0040](O0040-identical-code-folding.md), [O0095](O0095-branch-tail-merging.md), [O0399](O0399-profile-weighted-tail-merging.md) |

## The idea

Identical error and cleanup sequences are merged **aggressively** when they are
cold: runtime speed is irrelevant there, and every byte removed is a byte the
hot region does not have to share a page with.

[O0040](O0040-identical-code-folding.md) already folds byte-identical regions
under `$OPTIMIZE SIZE`. The refinement is to apply it by **temperature** rather
than globally — merge the cold ones always, leave the hot ones alone.

## Applies to

The Error-9 and Error-6 stubs, `TRY`/`FINALLY` cleanup tails, and the
`PRINT "..." : END` sequences that DOS-era code repeats per failure case.

## What it needs

- The congruence test of [O0040](O0040-identical-code-folding.md) plus a
  temperature signal ([O0268](O0268-profile-collection.md)) — or the structural
  classification that error paths are cold
  ([O0367](O0367-exception-handler-outlining.md)).
- The merged copy lives in the cold region, so the extra jump it costs is paid
  only on paths that were already exceptional.

## Requirements and acceptance

- **Must:** with source optimization enabled, deduplicate identical cold blocks in
  the same function in both SIZE and SPEED, independently of O0040's SIZE gate.
  A constant runtime-error block (including Error 6 and Error 9) is structurally
  cold. For other straight-line terminal or cleanup blocks, every incoming edge
  must be the unlikely zero/null equality outcome of a conditional branch,
  using the same static rule as O0275.
- **Must:** compare instruction kinds, types, flags, operands and call conventions
  exactly; normalize corresponding local SSA results, but never equate distinct
  external values or call targets. Keep the first congruent cold block and
  retarget direct edges to it; do not introduce a jump on a hot path.
- **Must:** preserve SSA, side-effect order and error/exit behaviour; refuse
  address-taken blocks, functions with hidden control flow, phis, escaping local
  definitions, unknown instructions, and cleanup successors with phis.
- **Should:** run late, after scalar and loop optimization, before instruction
  selection; retain the survivor in its original cold position.
- **Could:** use measured temperature and extend the same rule to multi-block or
  cross-function regions when their entry, relocation and liveness constraints
  are available. **Won't:** merge hot or unknown-temperature blocks in O0391,
  speculate instructions, or change the unoptimized pipeline.

Given two congruent cold blocks, when the optimizer runs, then both original
edges reach the single surviving sequence and the verifier accepts the result.
Given different operands, targets, observable flags, or an unsafe incoming
edge, when it runs, then neither block is folded. Repeating the pass is a no-op.

The reference is the terminal-block profitability rule described by
[LLVM BranchFolding](https://llvm.org/docs/doxygen/BranchFolding_8cpp.html)
(Apache-2.0 with LLVM exception); no external implementation code is reused.
The PB IR congruence and coldness rules are reused instead.
