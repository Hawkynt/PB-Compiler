# O0305 — Basic-block versioning

| | |
|---|---|
| **Status** | ✅ Implemented (bounded acyclic regions, multi-exit SSA repair, guard facts, target-gated memory contracts and profile/target profitability) |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/BasicBlockVersioning.cs`, `Ir/IrSsaUpdater.cs`, `Ir/Analysis/IrAlignmentAnalysis.cs`, `Ir/Analysis/IrAliasAnalysis.cs`, `Ir/Passes/RedundantMemory.cs`, `Ir/LlvmEmitter.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Gate** | `--optimize` |
| **Verified by** | `BasicBlockVersioningTests`, `BackendDialectDifferentialTests`, `IrPassObservableEquivalenceTests` |
| **Related** | [O0304](O0304-guarded-specialization.md), [O0156](O0156-path-sensitive-propagation.md), [O0107](O0107-branch-folding-through-phi.md), [O0139](O0139-alignment-versioning.md), [O0225](O0225-ssa-construction.md) |

## The idea

Create specialized copies of a CFG **region** for different fact sets — a range,
an alignment, a known value — and route execution into the right one. Where
path-sensitive propagation ([O0156](O0156-path-sensitive-propagation.md)) keeps
the facts *in the analysis*, versioning materializes them **in the code**, so
every downstream pass sees a region where the fact simply holds.

## Implemented

The pass starts from a conditional whose two guarded paths later reconverge. A
specialized copy is created only for an outcome that makes a later guard
provably constant. Contexts that do not buy a simplification continue to use the
original code, which remains the fully general fallback.

Additional predecessors are therefore safe rather than a reason to reject the
transform. If a third, fourth, or later path reaches the reconvergence without
the versioned guard fact, those edges remain attached to the original region.
Phi nodes at the region entry retain exactly the incoming contexts that still
reach that version.

### Bounded multi-block regions

Starting at the join, the pass considers increasingly large single-entry acyclic
regions, including forward chains and internal diamonds. Each interior block
must have all of its predecessors inside the region. Back edges, address-taken
blocks and additional external entries are excluded. Candidates are enumerated
in increasing block count; the shortest profitable region wins, with at most
four blocks and 32 source instructions per copy by default (see profitability policy).
The original fallback retains
all unversioned incoming contexts. Internal phis are mapped by `IrCloner`.

### Known-value facts

A direct reuse of the branch condition, or a structurally identical repeated
integer comparison, is bound to the selected branch result. Ordinary
`SimplifyCfg`/DCE then removes the redundant check and unreachable arm.

Direct condition reuse is recognized anywhere in the accepted acyclic region,
including an `IrSelect`, so a value computed after one or more bridge blocks can
still benefit from the version.

### Nullness and compound guard facts

Explicit pointer null comparisons use the existing nullness analysis's
recognition of both operand orders and equality/inequality predicates. Neither
dereferences nor integer address assumptions establish pointer nullness.

For I1 conjunctions, the true outcome proves both operands; for I1 disjunctions,
the false outcome proves both operands false. Nested conclusive expressions are
traversed to find comparison facts. The opposite outcomes remain generic unless
another independent fact establishes a specialization.

### Alias and dependence contexts

A pointer equality or inequality guard can be repeated in either operand order
and with the complementary predicate. This is a fact about the compared SSA
pointer values, not a blanket no-alias promise.

For a target explicitly declaring linear byte addresses, a dominating equality
guard on the exact pair establishes the same start address. A dominating
inequality guard proves disjointness only for two single-byte accesses;
larger accesses may overlap even at unequal starts. Unknown targets,
non-default address spaces, hidden control flow and unrelated pointers
do not acquire a contextual alias guarantee. The intra-block memory pass
may preserve a cached byte load/store value across a store proven disjoint
by this context. It still invalidates overlapping and unknown accesses.

Given a versioned pointer-inequality guard and two byte accesses, when the
linear-address contract is present, then the store to the other pointer does
not invalidate the cached value on the distinct-pointer version. The equality
version, wide accesses, and targets lacking the contract remain conservative.

### Integer range facts

For integer `value op constant` guards, O0305 consumes the existing
`IrRangeAnalysis` result at the guard and intersects it with the selected edge.
A later comparison of the same SSA value against another constant can therefore
fold even when it is not textually the same test.

For example, after `x < 256`:

- the true context proves `x < 512`;
- the false context proves `x < 128` is false;
- neither context is invented when the intervals still overlap the later test.

Signed and unsigned predicates keep the same conservative interval rules as the
range-analysis consumers: an unsigned interpretation is declined when the
known mathematical interval may be negative.

### Pointer-alignment facts

The target-neutral IR does not attach an unconditional machine alignment
promise. The memory-access contract queries the *current* CFG for an explicit
dominating alignment guard on the exact access pointer. A target must opt in
to linear integral pointer addresses; otherwise the result is one. LLVM
emission with an explicit flat x86 target triple may use this result as its
load/store alignment, while unspecified or other triples remain at `align 1`.
Non-default address spaces and hidden or address-taken control flow are not eligible. Recompute the query after
CFG or operand changes rather than retaining stale annotations.

Given a guarded load or store on the aligned version, when emitting for a
supported flat target, then its alignment reflects the guard; the undecided
fallback and a target without the linear-address contract still use one.
Neither a low-bit fact on a different pointer nor a failed guard suffices.

The low-bit reasoning itself is now shared infrastructure rather than O0305-private
folklore. `IrAlignmentAnalysis` records dominating alignment guards and explicit
round-up pointer arithmetic, and `IrValueFacts` exposes both current-point facts
and a conservative "under this branch outcome" query used before BBV has
materialized the specialized CFG. The canonical low-bit form

```text
(ptrtoint p AND (2^k - 1)) == 0
```

is recognized for `== 0` and `!= 0`. The implications are exact bit facts:

- 16-byte aligned implies 8-, 4- and 2-byte aligned;
- not 8-byte aligned implies not 16-, 32-, ... aligned;
- the reverse implications are deliberately not assumed.

Only masks exactly equal to `2^k - 1` qualify, and the same pointer SSA value
must underlie both checks.

## SSA repair across versions

Cloning a block that defines no externally used value is local. Once a version
adds a new CFG predecessor or a second definition of a value, SSA has to be
repaired explicitly.

The pass handles boundary phis and directly escaping definitions separately.

### Successor phis

`IrCloner` deliberately clones only the requested region. An outside successor
is therefore still the original block, and every phi in it needs a new incoming
for each cloned predecessor.

For every region edge `source -> successor`, O0305 copies the successor phi's
incoming from `source`, maps that value through the clone's value map, and adds
it under the cloned predecessor. If the original region becomes unreachable,
its old incoming is removed before the original blocks are deleted.

This follows the same structural requirement documented for LLVM
`CloneBasicBlock`: cloning a block does not repair successor phis automatically;
the caller that creates the new CFG edge must do so.

### Directly escaping definitions

A definition used directly after the versioned region gives the logical value
multiple SSA definitions — one in the generic region and one in every retained
specialization.

After retargeting the edges, the pass rebuilds dominance on the rewritten CFG.
For each escaping definition, the original (when retained) and mapped clone
definitions seed a live-in, iterated dominance-frontier update. Only blocks
from which a use can be reached without crossing another definition are live.
Merge phis are placed at their dominance frontiers. Existing phi operands are
rewritten individually at their incoming predecessor, not at the phi's block.
This supports distinct exits, later reconvergence, and loop paths outside the
cloned acyclic region without fabricating a value on a path that lacks one.

## Applies to

A repeated branch remains the simplest visible case:

```basic
IF x% < 256 THEN
  t% = 1
ELSE
  t% = 2
END IF

IF x% < 256 THEN PRINT t%
```

Both guarded contexts are profitable, so the original join disappears and two
specialized versions replace it.

A range implication can justify only one version:

```basic
IF x% < 256 THEN
  t% = 1
ELSE
  t% = 2
END IF

IF x% < 128 THEN PRINT t%
```

The `x >= 256` context knows the second test is false. The `x < 256` context does
not know whether `x < 128`, so that edge keeps using the original general region.

The guard may now live farther into a single-entry region, and a value produced there
may flow to a common exit. In that case the specialized and general definitions
are rejoined by an SSA phi before normal downstream optimization continues.

## Safety boundaries still in place

The pass still declines:

- loop headers/back-edge reconvergences;
- address-taken blocks and functions with hidden error/inline-asm control flow;
- an interior region block with any external predecessor;
- parallel boundary edges to one successor, because this IR's phis are indexed
  by predecessor block rather than individual CFG edge;
- regions above the applicable block/instruction budget.

These are not semantic limitations of BBV; they are the boundary of the current
bounded region rewrite.

## Requirements and acceptance criteria

- **Must:** preserve SSA when a copied definition reaches direct users through multiple exits,
  including downstream reconvergence, loop-carried paths outside the region, and phi operands
  whose use point is their incoming predecessor.
- **Must:** admit bounded acyclic single-entry regions with internal branches and reconvergence;
  no interior predecessor may come from outside the region. Try smaller regions first.
- **Must:** preserve the generic context, existing code-growth limits, boundary-phi mappings,
  and address-taken/back-edge exclusions. Every specialized copy must still prove a guard.
- **Should:** share the SSA repair with future region-cloning passes using the existing dominance
  frontier infrastructure, placing phis only where the logical value is live.
- **Must:** use target/profile evidence for bounded growth and keep the default limits without it.
- **Must:** only infer nullness from explicit pointer null tests, and decompose true conjunctions
  and false disjunctions of I1 comparisons. Other outcomes do not establish both operands.
- **Must:** expose machine alignment only for a compatible target and a currently dominating guard.
- **Must:** preserve width-aware alias/dependence semantics; only prove disjointness from unequal
  starts for single-byte accesses on an explicitly compatible target.
- **Won't:** invent alias guarantees or treat profile evidence as semantic proof.

### Profitability and profile policy

The default limit remains four blocks and 32 instructions per copy. SIZE limits
the search to two blocks and 16 instructions. A measured guard with at least
1024 edge traversals and a dominant outcome (at least 90%) may search six blocks
and 48 instructions. The upper tier of eight blocks and 64 instructions needs
a branch misprediction penalty of at least four cycles, an exact access-pointer
alignment guard meeting the target vector width, or a provable new word-operation
or integer-phi storage narrowing opportunity on the selected context. A vector
width alone is not evidence that an access benefits. Only the measured dominant
outcome may justify exceeding the default budget, and it must independently
prove a guard. A profile never supplies a
semantic fact. The enlarged candidate retains the other outcome as fallback.

Given a large join whose measured dominant outcome proves a later comparison,
when versioning runs with a non-SIZE objective, then a bounded hot copy is
allowed. Given no profile, insufficient samples, a cold profitable outcome, or
SIZE, then the larger candidate is rejected. Given a candidate beyond the
48-instruction/six-block tier, then target branch cost or an actual alignment
or narrowing opportunity must justify the upper tier.

### Observable acceptance criteria

- Given a repeated guard and a definition used directly on both outgoing edges, when
  versioning runs, then each exit receives the reaching definition from its actual predecessors.
- Given exits that later reconverge, when the definition is used there, then the iterated
  dominance frontier supplies a valid merge, without adding phis to paths where it is dead.
- Given a bounded diamond inside the single-entry region, when a guard at its reconvergence
  can be proved, then the copies retain the diamond's internal phi and specialize the guard.
- Given an external entry into an interior block, when no smaller region is profitable, then
  versioning leaves the original CFG unchanged.
- Given one undecided outcome, when the other is specialized, then the generic definition
  remains available on the fallback path and all phi operands are edge-correct.

The SSA update is based on the public contract of
[LLVM SSAUpdater](https://llvm.org/doxygen/classllvm_1_1SSAUpdater.html)
(Apache-2.0 WITH LLVM-exception), and the repository's existing Cytron-style
dominance frontiers. Implement independently against the IR API; no external code is needed.

## Limits and further extensions

The implemented contract is deliberately bounded. Nonconclusive Boolean outcomes,
unknown pointer models, wide accesses with unequal starts, dynamic disjoint-range
facts not proved by the existing analysis, cyclic regions and cold oversized
contexts retain generic behavior. The upper-tier budget estimates profitability
from concrete downstream opportunities rather than promising a measured machine-code
speedup; exact post-selection profitability is a further refinement.

The executed dialect regression compares unoptimized and optimized output bytes
and independently calculated values. The full vintage-compiler oracle matrix
remains the external acceptance gate; the presence of the regression tests does
not assert that this matrix has been run.

## References

The implementation is clean-room C# over PB-Compiler's existing `IrCloner`,
`IrRangeAnalysis`, `IrDominators` and SSA APIs; no external implementation code
was copied or translated.

- Chevalier-Boisvert & Feeley, *Simple and Effective Type Check Removal through
  Lazy Basic Block Versioning*, ECOOP 2015 — context-specialized blocks under a
  per-block version limit.
- Melançon, Feeley & Serrano, *Static Basic Block Versioning*, ECOOP 2024 —
  ahead-of-time BBV, bounded versions, and retaining only specializations that
  improve generated code. The paper is published under CC BY 4.0.
- [LLVM Language Reference](https://llvm.org/docs/LangRef.html) — load/store
  alignment is a semantic contract, not a hint. The flat target opt-in and
  current-CFG proof avoid inventing alignment for segmented or unknown targets.
- LLVM `CloneBasicBlock` / `Cloning.h` — consulted for CFG/SSA cloning mechanics;
  its documentation explicitly requires callers to repair cloned phis and
  successor-phi incoming edges. LLVM is Apache-2.0 WITH LLVM-exception.
- LLVM basic-block path cloning — consulted as an architectural example of
  cloning a path by redirecting an entering edge and remapping its copied
  blocks; no implementation code was copied.
- PB-Compiler's own [O0225](O0225-ssa-construction.md) / `Mem2Reg` — the existing
  Cytron-style dominance-frontier construction remains the intended basis for the
  general multi-exit SSA updater rather than duplicating a new analysis in O0305.
