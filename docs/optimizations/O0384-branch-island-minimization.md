# O0384 — Branch island minimization

| | |
|---|---|
| **Status** | ✅ Implemented for profile-reordered x86-16 fragments — bounded veneer-aware placement using final relaxed encodings |
| **Stage** | Layout |
| **Source** | `Emit/PostLinkLayout.cs` (PostLinkLayoutPlanner, PostLinkLayoutRewriter) |
| **Tests** | `Emit/BranchIslandMinimizationTests.cs`, `Emit/PostLinkLayoutTests.cs` |
| **Related** | [O0383](O0383-call-displacement-optimization.md), [O0382](O0382-post-layout-branch-relaxation.md), [O0363](O0363-interprocedural-block-placement.md) |

## The idea

An 8086-class conditional branch outside the signed-byte range (-128 to +127
from the following instruction) needs an inverted short conditional over a
near jump. The near jump is the local veneer. In the single 64 KiB code segment
it can reach any offset modulo 65536; 386-class targets instead have a native
near conditional and need no such veneer.

## Requirements

- **Must:** refine profile-driven fragment orders on pre-386 targets, preserving
  the entry block and at least the selected order's weighted fall-through count.
- **Must:** count actual five-byte terminal conditional veneers after the same
  monotone relaxation used for final emission, not distances in the old image.
  Accept only strictly fewer veneers and no increase in total function bytes.
- **Must:** retain the existing safe long conditional when no admissible
  improvement exists; preserve the CFG, exports and relative/absolute fixups.
  Reject a speculative move if the ordinary rewriter cannot remap it.
- **Should:** search deterministic single-block moves of a veneer source or
  target, at most 64 candidate evaluations per function. Restart after an
  improvement, so removing one veneer can expose another opportunity.
- **Could:** extend the search across functions when O0363 permits it.
- **Won't:** move opaque code, invent cross-segment branches, expand retained
  opaque short branches, or change the 386+ layout policy.

## Observable behaviour

- Given a hot fall-through and an intervening cold block that forces a veneer,
  when the target can be moved without losing that fall-through, then the
  emitted branch is short and its recorded target is unchanged in CFG identity.
- Given a displacement of +127, when the branch is relaxed, then no veneer is
  needed; given +128, then placement may remove the veneer if admissible.
- Given an unavoidable veneer, when placement is refined, then the existing
  inverted conditional and near jump remain valid.
- Given a 386-class target, when a near conditional is necessary, then the
  original profile-driven order and native encoding remain unchanged.

## References

The instruction ranges and encodings follow Intel's
[8086 Family User's Manual](https://www.ceibo.com/eng/datasheets/Intel_8086_Family_Users_Manual.pdf)
and [instruction reference](https://intel.github.io/SDM/instruction/JMP.html).
The implementation extends the existing LGPL-3.0-or-later O0382 rewriter;
no external implementation code or dependencies are imported.
