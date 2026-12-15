# O0387 — Return-continuation clustering

| | |
|---|---|
| **Status** | ✅ Implemented for explicitly profiled same-unit routed fragments; profile collection and cross-unit placement remain separate |
| **Stage** | Layout, after O0276 and before final linker bases |
| **Source** | `Emit/ReturnContinuationClustering.cs`, `Emit/PostLinkLayout.cs`, `Emit/Linker.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Emit/ReturnContinuationClusteringTests.cs` |
| **Related** | [O0386](O0386-caller-callee-colocation.md), [O0364](O0364-hot-path-block-chaining.md) |

## The idea

A call's **continuation** — the block that runs when the callee returns — is
fetched immediately after the callee's last instruction. Placing the common
continuation near the callee improves temporal fetch locality: the return lands
in code that is already in the queue, the line or the page.

It is the return-edge counterpart of
[O0386](O0386-caller-callee-colocation.md)'s call edge, and it matters most when
a callee is small and hot.

## What it needs

- Return-edge weights, which for a direct call are the call's own counts, but
  for a shared callee split across many callers require per-call-site attribution
  ([O0268](O0268-profile-collection.md)).
- The usual conflict: one callee has many continuations, and only one can be
  adjacent — so the placement is a weighted choice, not a rule.

## Placement contract

- Must: consume explicitly attributed return counts keyed by callee exit block,
  caller block and zero-based ordinal among the caller block's internal relative
  calls in instruction order. A direct call's count can supply the return count
  when it has a single returning exit; multiple exits need separate attribution.
  Never infer return counts from point samples or callee totals.
- Must: resolve the direct CALL fixup to the callee entry and use the exact
  post-CALL address as the continuation when it lies inside the retained block
  body (a terminal-boundary continuation is conservatively excluded). Ignore unresolvable, recursive,
  zero-count and cross-unit observations.
- Must: keep the original start of each contiguous fragment-covered region
  pinned, never cross opaque code gaps, and retain every call, return and CFG
  edge. Reuse the fragment rewriter for branch relaxation and relocations.
- Must: choose a deterministic layout that strictly reduces the sum of
  count-weighted byte distances between exit end and continuation; check the
  actual rewritten layout before accepting it. No profile means no change.
- Should: try moving an exit fragment next to its most profitable continuation
  (before or after the call-containing fragment); competing sites are scored
  together, not independently.
- Could: split a call-containing block at its continuation for finer placement.
- Won't: infer indirect returns, split machine instructions, cross opaque gaps
  or change the calling convention.

### Observable behavior

Given two callers sharing a callee and different return counts, when the
linker applies the profile, then the weighted return distance decreases and
the hotter continuation wins when the costs favor it. Given absent, stale or
zero evidence, the code remains unchanged. Given moved fragments, calls still
target the original callee entry, CFG branches and relocations are repaired,
and return addresses still point to the original continuation instructions.

### Reference

Pettis and Hansen, *Profile Guided Code Positioning*, PLDI 1990,
https://doi.org/10.1145/93542.93550 (weighted placement principle).
The implementation is original and uses the existing PBU rewriter; no
external implementation code or dependency is imported.

## Integration and verification

Supply counts through `PostLinkProfile.AddReturnCount(exit, caller, ordinal, count)`
and pass the profile to `Linker.UsePostLinkProfile` (or the existing code generator
profile property on the linked path). Duplicate observations saturate at
`ulong.MaxValue`. The placement uses a temporary region-local ID space only
during rewriting; the emitted linked fragment map restores every original
function and block identity. Unsupported relocation/branch rewrites leave the
original layout intact. The pass is independent of the front-end dialect and
optimizer mode, but no claim of full dialect-oracle verification is made until
those checks have run. The ordinary no-profile path is unchanged.
