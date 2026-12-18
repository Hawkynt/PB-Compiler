# O0398 — Branch target alignment

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | `Emit/PostLinkLayout.BranchAlignment.cs`, `Emit/Linker.cs`, `CodeGen/TargetCost.cs` |
| **Verified by** | `BranchTargetAlignmentTests` (link addresses, relocations, dispatch, gating, short branch and image capacity boundaries) |
| **Gate** | Explicit `PostLinkProfile` + optimized SPEED x86-16 link targeting 486+ |
| **Stage** | Layout |
| **Related** | [O0231](O0231-loop-top-alignment.md), [O0378](O0378-cache-line-block-placement.md), [O0397](O0397-indirect-target-clustering.md) |

## The idea

Loop tops are aligned today ([O0231](O0231-loop-top-alignment.md)); other
**heavily taken branch destinations** are not — a hot `SELECT` arm, a common
indirect target, the merge point of a hot diamond. Aligning those according to
the target's fetch rules gives the same benefit for the same reason.

## What it needs

- Target-taken counts ([O0268](O0268-profile-collection.md)), so only the
  destinations that matter are padded
  ([O0379](O0379-selective-loop-alignment.md) makes the same argument for
  loops).
- The fetch rules per target ([O0174](O0174-target-cost-models.md)) — alignment
  granularity differs, and on an 8086 there is none worth having.
- The padding must be **unreachable by fall-through**, or it executes; for a
  branch destination that means the pad goes before the label, after an
  unconditional transfer.

## Requirements and acceptance

- **Must:** On a 486+ SPEED link with an explicit edge profile, align a
  non-entry target to a 16-byte code-segment boundary only when the physical
  predecessor ends in an unconditional transfer. The target label, exports,
  relative transfers and absolute code references must all name the instruction
  after the pad; no execution path may fall through the NOPs.
- **Must:** Keep the existing layout unchanged for missing, zero or cold
  observations, for fall-through targets, and for disabled/size/older-CPU
  optimization. Sum matching incoming CFG edge counts with saturation. A hot
  target has at least 32 observations and at least one eighth of the hottest
  incoming target count in its function (round the latter threshold up).
- **Must:** Work after normal profile-driven placement and branch relaxation,
  using the final unit base, not its temporary offset. If an existing short
  branch would no longer reach, decline alignment for that unit rather than
  emitting a broken branch. Do not let optional padding overflow the near
  image size limit.
- **Should:** Attribute no instruction samples to padding; retain the
  original fragment lengths and stable IDs.
- **Could:** Extend the proof of unconditional transfer to additional opaque
  dispatch encodings when their terminal metadata is available.
- **Won't:** Insert a new jump just to enable padding, change profile collection,
  guess heat without evidence, or align unsupported target architectures.

Given a profiled jump-only destination, when linking for SPEED on a supported
CPU, then its final address is aligned and all references skip the padding.
Given a cold or fall-through destination, an unsupported CPU, a size objective
or no profile, then there is no additional padding. Given an existing short
branch at its displacement limit, when padding would invalidate that branch,
then the original layout is retained.

The policy is consistent with the documented GCC
[`-falign-jumps`](https://gcc.gnu.org/onlinedocs/gcc/Optimize-Options.html)
optimization (jump-only targets, not fall-through labels). The implementation
uses the existing PBU relocation model; no external implementation code is reused.

## Integration and limits

The linked-image path consumes the existing `CodeGenerator.PostLinkProfile`
hook. It aligns only fragment-aware code with an explicit terminal jump
record or preserved indexed dispatch metadata; unprofiled, opaque and
fall-through code is left alone. Padding is not included in fragment ranges.
A retained short branch whose displacement would overflow causes the unit's
alignment to be declined; no re-encoding is attempted at this final stage.
The standalone COM/EXE path and automatic profile collection are outside the
current post-link profile infrastructure.
