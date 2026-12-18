# O0369 — Cold return-path outlining

| | |
|---|---|
| **Status** | ✅ Implemented for interleaved guarded single-return blocks on the optimized routed x86-16 path |
| **Source** | `Backend/MachineBranchCleanup.cs`, `Backend/PostRegisterAllocationPeepholes.cs` |
| **Verified by** | `ColdReturnPathOutliningTests`; `tests/diff/COLDRET.BAS` (PB35/PB36 oracle battery) |
| **Stage** | Layout |
| **Related** | [O0103](O0103-shared-epilogue.md), [O0366](O0366-hot-cold-function-splitting.md), [O0104](O0104-block-placement.md) |

## The idea

Early returns — the argument-validation `EXIT SUB`, the "nothing to do" guard,
the failure return — sit at the top of a procedure, right in front of the code
that actually runs. Moving them out leaves the guard as a forward branch to a
distant block and the hot body as the fall-through.

## Applies to

```basic
SUB Process(BYVAL n%)
  IF n% <= 0 THEN EXIT SUB   ' rare, but occupies the entry path
  IF busy% THEN EXIT SUB
  ...                        ' the hot body
END SUB
```

## What it needs

- Placeable fragments ([O0360](O0360-basic-block-fragments.md)) and a coldness
  signal — a profile, or the static heuristic that an early `EXIT` guarded by a
  validity test is unlikely ([O0104](O0104-block-placement.md)).
- The epilogue those paths reach may be shared
  ([O0103](O0103-shared-epilogue.md)), so the outlined block usually contains a
  jump rather than a copy of the teardown.

## Specification

- **Must:** in optimized routed x86-16 code, outline an interleaved return
  block when a two-way guard is immediately followed by that block and its
  other successor. Keep the entry first, keep the continuation as fall-through,
  and preserve both CFG edges, return values, side effects and frame teardown.
  Do not synthesize or share epilogues; move the existing block intact.
- **Must:** preserve unoptimized code and decline ambiguous control flow
  (inline assembly, address-taken return blocks, multiple predecessors, or
  incomplete branch/return metadata). Never introduce a fall-through from the
  previous end of the function.
- **Should:** use measured machine-block execution counts when both successors
  have them; outline only the less-executed return arm. With neither count and
  a SPEED objective, assume the early return is cold if the continuation is not
  itself a return, or if the early return has a strictly shorter machine
  instruction sequence. Under any other objective an unprofiled return stays
  where [O0094](O0094-branch-inversion.md)'s size rule places it, beside its branch.
  Partial counts and equal-sized unprofiled return arms do not justify a move.
- **Could:** use a future general fragment layout pass to outline larger
  multi-block cold regions.
- **Won't:** split a function into separate callable procedures or introduce
  shared epilogues (O0103); change non-x86-16 backends.

### Observable behavior

- Given consecutive guards with interleaved early exits, when optimized,
  then the continuation blocks are adjacent and the original return blocks
  form a suffix, with each guard branching to its own exit on the same condition.
- Given a guard already reduced to a conditional branch and cold fall-through,
  when outlined, then the condition is inverted and the hot arm falls through.
- Given a profile preferring the return arm, an ambiguous pair of returns, or
  opaque control flow, when placement runs, then it leaves that layout alone.
- Given calls exercising each exit and the ordinary body, when compiled in
  either optimizer mode, then the observable output is identical.

Placement runs in the existing post-allocation branch-cleanup stage before
generic jump-target placement. The assembler performs its normal branch
relaxation; O0360 records the resulting machine-block boundaries for subsequent
linker placement. A supplied final-link profile may independently choose a
different physical order. The static heuristic is deliberately local, not a
claim that every early return is cold.

Reference: [LLVM branch probability analysis](https://llvm.org/doxygen/classllvm_1_1BranchProbabilityInfo.html)
and [machine block placement](https://www.llvm.org/docs/doxygen/MachineBlockPlacement_8cpp.html)
(Apache-2.0 with LLVM exceptions). Independent implementation of the repository's
guard heuristic; no upstream implementation code or dependencies are imported.
