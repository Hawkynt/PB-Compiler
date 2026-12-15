# O0366 — Hot/cold function splitting

| | |
|---|---|
| **Status** | ✅ Implemented for profiled PBU2 x86-16 units |
| **Stage** | Layout |
| **Source** | `Emit/PostLinkLayout.cs` (`PostLinkLayoutPlanner`, `PostLinkLayoutRewriter`), `Emit/Linker.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Emit/HotColdFunctionSplittingTests.cs`, `PowerBasic.Compiler.Tests/Emit/PostLinkLayoutTests.cs` |
| **Related** | [O0105](O0105-hot-cold-splitting.md), [O0275](O0275-cold-code-outlining.md), [O0363](O0363-interprocedural-block-placement.md) |

## The idea

Split one procedure into **two independently placeable fragments** — a hot part
and a cold part — connected by a jump. The hot fragment joins the hot cluster;
the cold one goes to the cold region, where it costs no page and no cache line
until it runs.

Where [O0275](O0275-cold-code-outlining.md) creates a *callable* cold
procedure, this keeps one logical procedure whose halves simply live apart.

## What it needs

- Placeable fragments ([O0360](O0360-basic-block-fragments.md)) and block counts.
- The frame must remain valid across the split: the cold half runs with the same
  BP frame, so the jump is intra-procedural and the two halves cannot be
  separated by anything that changes the stack.
- Distance handling: a far-flung cold half may need a near rather than a short
  jump ([O0384](O0384-branch-island-minimization.md)).

## Specification

**Must:** given a fragment-aware x86-16 unit and a profile with a nonzero entry
count, classify explicitly counted non-entry blocks at or below 1% of entry
heat as cold. Missing counts are unknown, not zero. Require a CFG edge from a
hot block into the cold partition. Keep block #0 and all other blocks hot.
With no qualifying partition, retain the existing O0276 layout policy.

**Must:** preserve each function's identity, CFG, entry/prologue, instruction
bodies, BP frame and return convention. Partition the existing O0276 order
stably into hot and cold subsequences. Keep hot functions in their original
unit order; place their cold subsequences together after the last
fragment-aware function in the unit, before any trailing opaque bytes.
Opaque regions and unsplit functions keep their original byte order.
No helper, call, new frame or new exported symbol is introduced.

**Must:** rebuild terminal control from the actual physical successor, then
relax against the complete unit placement (including intervening opaque
bytes and other functions). Remap exports, internal relative references and
ordinary fixups using the O0360/O0382 machinery. If a split cannot be
represented safely, fall back to the original unsplit O0276 layout.

**Should:** retain the existing deterministic tie/order policy and leave
unprofiled and non-fragment-aware inputs unchanged.

**Could:** use a target-specific page/cache cost model to refine the threshold.
**Won't:** introduce callable outlining, cross-unit clustering, or new object
format metadata in this pass.

### Observable behavior

- Given a hot procedure with a rare arm and another function, when linked
  with counts, then the rare arm is after the other function and its
  original BP-relative instructions and edges remain intact.
- Given a cold arm beyond short-branch reach, when linked for 8086 or 386,
  then the appropriate long conditional and near return-to-hot jump reach
  their original CFG targets.
- Given missing counts, an unsampled entry, or no qualifying cold arm,
  when linked, then no split is introduced.

The split is speculative: a retained short branch whose displacement no
longer fits or a linked image exceeding the 64 KiB segment budget triggers
unsplit O0276 layout. The existing PBU2 representation is unchanged; the
final linked map retains the original function and block IDs even when their
byte ranges are separated.

Reference: [LLVM BOLT's command-line reference (`profile2` splitting)](https://llvm.googlesource.com/llvm-project/+/570e09047c23108d5498326cb259e4b79288ddc4/bolt/docs/CommandLineArgumentReference.md),
used as design background only. No external implementation code is reused.
