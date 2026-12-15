# O0402 — Layout-aware outlining

| | |
|---|---|
| **Status** | ⬜ Planned |
| **Stage** | Whole-program |
| **Source** | [`LayoutAwareOutlining`](../../PowerBasic.Compiler/Ir/Passes/LayoutAwareOutlining.cs), [`ColdCodeOutlining`](../../PowerBasic.Compiler/Ir/Passes/ColdCodeOutlining.cs) |
| **Tests** | [`LayoutAwareOutliningTests`](../../PowerBasic.Compiler.Tests/Ir/LayoutAwareOutliningTests.cs) |
| **Related** | [O0275](O0275-cold-code-outlining.md), [O0400](O0400-page-boundary-outlining.md), [O0401](O0401-layout-aware-inlining.md) |

## The idea

Outline code **specifically so that** the remaining hot region fits into one
cache line, one page, or one segment. The goal is not the outlined fragment's
own cost but the *fit* of what is left behind — the inverse of
[O0401](O0401-layout-aware-inlining.md)'s question.

Together they make one decision with two directions: move code out of the hot
region, or pull it in, according to what makes the hot region fit.

## What it needs

- A **fit target** — the line, page or segment size from the target model
  ([O0174](O0174-target-cost-models.md)) — and the current size of the hot
  region, which only the layout stage knows.
- The extraction mechanics of [O0275](O0275-cold-code-outlining.md): live values
  at the boundary, and the frame the outlined code runs on.
- An iteration between outlining and placement, since each changes the other's
  input.

## Specification

### Must

- Reuse O0275's safe terminal-region extraction, live-in limits, helper ABI and
  NOINLINE protection; layout profitability must never override legality.
- A layout-aware caller supplies a fit boundary in bytes (cache line, page or
  segment) from its target and the current and predicted hot spans, including
  the caller-side replacement, branch encodings, frame and alignment costs.
  A span is described by its byte start and nonzero byte length.
- Extract only if the original span crosses a boundary, the predicted span
  fits entirely within one boundary, and the predicted span is strictly
  smaller. A span ending exactly at a boundary fits; a start near the end of
  a boundary can fail even when the length is less than the boundary size.
- Missing layout facts decline the candidate. A layout-aware caller must
  recompute its prediction for each candidate against the current IR after
  any accepted extraction. Never infer byte sizes from IR instruction counts.
- With no layout-aware caller, preserve O0275's established behavior.
- Observable output must remain byte-identical to the dialect oracle with
  optimization enabled or disabled.

### Should

- Connect native placement and size prediction to the decision, and validate
  the resulting placement after selection, allocation and branch relaxation.
  If final fit cannot be established, undo the speculative extraction.
- Keep the ordinary SPEED pipeline independent of unavailable layout facts.

### Could

- Consider several fit boundaries or combined cold candidates in a later
  placement iteration.

### Won't

- Extract arbitrary joining regions, invent frame sharing, or guess target
  geometry when the layout consumer cannot provide it.

## Behaviour and verification

- Given a safe cold arm and a measured crossing span, when extraction predicts
  a smaller span that fits the requested boundary, then the existing
  outliner creates a private helper and preserves the verified SSA.
- Given an already fitting span, a still-crossing predicted span, no reduction
  or missing measurements, when layout-aware outlining runs, then it leaves
  the original function unchanged.
- Given an unsafe arm, when a layout prediction would otherwise favor
  extraction, then the existing safety checks still reject the arm.
- Given multiple candidates, when an extraction succeeds, then the next
  prediction sees the updated function rather than stale size data.

Reference: [LLVM Machine Function Splitter RFC](https://lists.llvm.org/pipermail/llvm-dev/2020-August/144012.html)
describes the instruction-cache motivation for moving cold blocks out of hot
functions. The PB implementation uses its existing extraction mechanism;
no LLVM implementation code is reused.

## Implementation status

The fit predicate and its integration with the existing safe extraction pass
are implemented for consumers supplying current layout predictions. Ordinary
O0275 behavior is unchanged. The production compiler does not yet supply
those predictions: the final byte layout is produced after the SSA extraction
stage and there is no feedback from that stage to this pass. O0402 therefore
remains planned until a production consumer and end-to-end verification are
in place.
