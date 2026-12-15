# O0306 — Loop versioning

| | |
|---|---|
| **Status** | 🟡 Partial — combined guarded specialization; full consumer/oracle validation pending |
| **Stage** | Mid-end |
| **IR** | ✅ `Ir/Passes/LoopVersioning.cs`, `LoopVersioningMemoryFacts.cs`, `RedundantMemory.cs`, `Ir/Analysis/IrAlignmentAnalysis.cs`; in `IrMiddleEndPipeline.Standard()` after LICM/unswitch and before DCE |
| **Verified by** | `LoopVersioningTests`, `IrPassObservableEquivalenceTests`, `BackendErrorTrapTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0304](O0304-guarded-specialization.md), [O0152](O0152-vector-alias-versioning.md), [O0130](O0130-trip-count-versioning.md), [O0117](O0117-bounds-check-merging.md) |

## The idea

Keep the fully general loop, and generate a second one whose expensive per-iteration
checks can be removed when one preheader guard proves the assumptions for the complete
iteration range.

That is the standard loop-versioning shape: a runtime test selects either the original
conservative loop or a cloned loop specialized under stronger facts. LLVM's
`LoopVersioningLICM` describes the same sequence — build a runtime check, clone the
loop, specialize the clone, and branch to one version or the other — while GCC's
vectorizer documentation describes runtime alignment/dependence tests selecting
optimized and unoptimized loop versions.

## Requirements and implementation

- **Must:** preserve the original loop and all its checks as the fallback; select a clone with a single combined guard.
- **Must:** prove generated Error 9 and Error 6 predicates over the entire induction interval, including the original signed width of every intermediate affine operation. Treat invariant SSA values as already evaluated, not as mathematical expressions to recompute.
- **Must:** accept only the exact generated signed overflow predicate (add/subtract sign rule or widened affine constant multiply with signed range limits), not a source Error 6 condition or a predicate which merely depends on arithmetic.
- **Must:** require nonzero step and a conservative no-wrap termination bound; preserve SSA exit values and observable errors.
- **Must:** use half-open disjoint byte ranges and alignment predicates for supported near-pointer accesses. Only the fast clone receives memory facts.
- **Must:** expose guarded memory facts to the existing memory and alignment analyses only within the proven loop body and while the selecting edge dominates the access. Both alias facts must belong to the same guard scope. A header can execute once after the last body iteration, so header accesses never inherit the body's range proof.
- **Must:** specialize canonical alignment comparisons in the fast body when the guarded access proves their outcome; leave the fallback untouched. An alignment-only loop does not need a second pointer or a write to qualify, and an alignment-only guard does not establish no-alias facts.
- **Should:** accept affine subscripts and non-unit or runtime signed strides when their guard is representable.
- **Could:** refine conservative endpoint or duplication budgets in a later optimization.
- **Won't:** speculate through error handlers, inline assembly, unsupported types or CFGs, or unproved checks.

## Observable behavior

- Given an affine subscript with an intermediate operation that wraps, when the widened endpoint expression appears in bounds, then the guard must reject that unsafe fast path.
- Given a source Error 6 condition depending on signed arithmetic, when the loop is inspected, then the source condition must remain intact.
- Given a widened signed multiply by a constant, when the exact product at either endpoint exceeds the original width, then the checked loop must run; otherwise the clone may omit the generated Error 6 check.
- Given safe signed affine arithmetic, when the single preheader guard succeeds, then the generated checks may be removed from the clone and the original loop remains checked.
- Given overlapping or misaligned near-pointer ranges, when the preheader guard fails, then execution uses the original loop without fast-path memory facts.
- Given a repeated load separated by a store to a different guarded root, when redundant-memory elimination runs, then only the fast copy may forward the load. Alignment analysis must likewise distinguish the fast access from its fallback, and a canonical alignment comparison must fold only in the fast body.
- Given a loop with only one pointer root and a removable alignment comparison, when versioned, then the aligned clone has no alias group and the unaligned fallback retains the comparison.
- Given a memory access in the loop header, when the final header test can execute outside the body interval, then no guarded memory fact is attached to that access.
- Given unsupported or statically impossible guards, when the pass runs, then it declines without cloning.

## Example

```basic
$ERROR BOUNDS ON
SUB Scale(BYVAL n%)
  DIM a%(0 TO 31), i%
  FOR i% = 0 TO n%
    a%(i%) = i%
  NEXT
END SUB
```

Conceptually becomes:

```text
if 0 <= 0 and n <= 31 and n < INTEGER_MAX then
  fast loop      // cloned Error 9 branches are false
else
  checked loop   // original loop and checks
end if
```

Zero-trip cases are allowed to choose the fallback conservatively; the optimization is
not required to make the fast guard minimal, only sufficient. A guard that is already
provably false from literals is not versioned at all.

## Safety boundaries

The pass recognizes canonical signed inclusive loops with a single structural exit, no external body entry and a bounded duplication budget. Guard arithmetic uses signed i64 for affine expressions over signed values up to 32 bits. Runtime zero steps, unsupported expressions, multi-exit loops, armed error handlers and inline assembly are not speculated. Unrecognized checks stay in the clone. The fallback retains all checks.

The existing memory plan supports two or three ambiguous near-pointer roots with at least one store. Alignment is a power-of-two property of all offsets in a root group; range guards also reject offsets outside the 16-bit segment. Facts are attached to cloned instructions, not to the fallback.

## Remaining O0306 scope

The implementation has progressed beyond the original unit-step slice. Full consumer integration of alias/alignment facts, additional overflow forms, and all-dialect oracle validation remain to be verified before marking the optimization complete.

## References and licensing

- LLVM `LoopVersioningLICM` / loop-versioning utilities — Apache-2.0 WITH LLVM-exception;
  used as architectural/reference material for the guarded original+clone shape.
- GCC tree vectorizer loop-versioning documentation — GPL; used only as a behavioural
  oracle/reference for the runtime-test + conservative-fallback model.

No external implementation code was copied or translated; the pass is an independent
implementation over PB-Compiler's IR and existing `IrCloner`/SSA conventions.
