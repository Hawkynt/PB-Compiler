# O0392 — Hot-code duplication

| | |
|---|---|
| **Status** | ✅ Implemented (bounded, profile-weighted shared-tail duplication) |
| **Stage** | Layout + mid-end |
| **Source** | `Ir/Passes/HotCodeDuplication.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/HotCodeDuplicationTests.cs` (IR regression coverage; external oracle pending) |
| **Related** | [O0390](O0390-superblock-side-entry.md), [O0391](O0391-cold-code-deduplication.md), [O0095](O0095-branch-tail-merging.md) |

## The idea

The exact opposite of deduplication, applied where the temperature is opposite:
a small **shared hot** block reached from two places costs a jump from at least
one of them, and often a hot-to-cold transfer. Duplicating it into both
predecessors removes the branch and keeps each copy adjacent to its user.

Merging and duplicating are the same trade seen from two temperatures — which is
why they need one policy, not two independent passes
([O0399](O0399-profile-weighted-tail-merging.md)).

## Applies to

A shared loop-exit tail, a common increment sequence, a small epilogue reached
from two hot arms ([O0103](O0103-shared-epilogue.md) chooses the other way for
cold ones).

## What it needs

- A size and temperature threshold, and the CFG maintenance of
  [O0390](O0390-superblock-side-entry.md).
- Honesty about the interaction: duplicating hot code grows the hot working set
  ([O0375](O0375-working-set-minimization.md)), so the win has to be measured
  rather than assumed.

## Contract

- **Must:** in SPEED mode, consume the existing current-CFG edge counts from
  `IrModule.Profile`. No observation, opaque control flow, SIZE mode or disabled
  optimization means no duplication.
- **Must:** duplicate a small shared tail into its unconditional predecessors,
  removing the original tail only when every incoming edge is eligible. Preserve
  each incoming phi value, instruction order, outgoing successor phi and entry.
  Reject address-taken blocks, source-empty loops, backedges into the tail,
  unsupported instructions and definitions escaping except through successor phis.
- **Must:** each incoming edge has at least 32 observations and at least one
  eighth of the hottest current edge in the function (rounded up). Limit to four
  predecessors, eight instructions including phis and terminator, and eight
  additional cloned IR instructions (conservative upper bound). Transform at most
  one tail per function per late invocation; do not rerun with stale counts.
- **Must:** compare profile-weighted non-adjacent unconditional transfers before
  and after the hypothetical physical layout. Require a strict saving of more
  than eight observed transfers per additional cloned instruction. The IR count
  is a conservative size proxy, not a byte or timing guarantee. A shared return
  or unconditional continuation is supported; conditional/switch tails are not.
- **Should:** run after ordinary CFG simplification and before native-only device
  lowering, so the existing SIZE-only assembler tail folding cannot undo it.
  The SPEED/SIZE objective is the common policy boundary until O0399 extends it.
- **Could:** use target-specific instruction sizes, multi-block regions and a
  refreshed profile for additional copies.
- **Won't:** introduce profile collection, new dependencies or speculative heat.

## Observable behaviour

Given two hot arms sharing a short return tail with an incoming phi, when the
late duplication policy runs, then each arm returns its own computed result
without a jump to the shared tail, with identical SSA semantics.

Given a shared tail with a successor phi, when duplication is profitable, then
the successor receives the corresponding mapped value on each new edge.

Given missing/cold observations, excessive growth, an address-taken tail,
opaque control flow or a loss of weighted fall-through, when the policy runs,
then the original CFG remains unchanged.

## Reference

LLVM's [MachineBlockPlacement](https://llvm.org/doxygen/MachineBlockPlacement_8cpp.html)
and [TailDuplicator](https://llvm.org/docs/doxygen/classllvm_1_1TailDuplicator.html)
(Apache-2.0 with LLVM exception) establish the profile/size tradeoff. This is an
independent IR implementation using the repository's existing cloner and profile
model; no upstream implementation code is reused.

The native selector can choose reverse postorder rather than the physical IR
order; the weighted transfer model is an IR estimate, not a measured native
branch count. End-to-end profiling/CLI collection remains O0268, and a unified
profile-aware cold-tail merging policy remains O0399.
