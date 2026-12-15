# O0402 — Layout-aware outlining

| | |
|---|---|
| **Status** | ✅ Implemented (standalone DOS SPEED; supplied layout on other targets) |
| **Stage** | Whole-program |
| **Source** | [`LayoutAwareOutlining`](../../PowerBasic.Compiler/Ir/Passes/LayoutAwareOutlining.cs), [`ColdCodeOutlining`](../../PowerBasic.Compiler/Ir/Passes/ColdCodeOutlining.cs), [`CodeGenerator.LayoutOutlining`](../../PowerBasic.Compiler/CodeGen/CodeGenerator.LayoutOutlining.cs), [`TargetCost`](../../PowerBasic.Compiler/CodeGen/TargetCost.cs) |
| **Verified by** | [`LayoutAwareOutliningTests`](../../PowerBasic.Compiler.Tests/Ir/LayoutAwareOutliningTests.cs), [`BackendLayoutAwareOutliningTests`](../../PowerBasic.Compiler.Tests/Backend/BackendLayoutAwareOutliningTests.cs) |
| **Gate** | `pbc` standalone DOS executable/COM, `$OPTIMIZE SPEED`, optimizer enabled and 486+; explicit `CodeGenerator.CompileLayoutAwareDos` for library callers |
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

- For standalone DOS SPEED builds targeting 486 or later, defer static O0275
  extraction and use bounded trial compilation at the native SSA/machine
  boundary. Compare the emitted caller's final start and end labels after
  allocation, frame emission, scheduling and branch relaxation. Count the
  entire caller, including the cold call stub; the separate helper is outside
  that span. Do not retain a trial with missing labels, a discarded helper,
  diagnostics, or a zero-length artifact.
- The 486 has a 16-byte cache line; Pentium/P6 has a 32-byte line. The DOS load
  segment is only paragraph-aligned, so require a crossing before and fit after
  for every possible 16-byte load phase. Do not model paging in real mode.
- Start with a complete ordinary unoutlined artifact for eligible builds.
  Visit eligible terminal cold candidates deterministically, compiling one
  trial at a time. After each accepted trial, use its actual layout as the
  next baseline; reject a trial that invalidates an earlier accepted fit.
  If the measured shortened caller is small enough but relaxation moved its
  entry out of a fitting phase, allow one placement retry with at most 15
  NOPs before a source procedure's entry. Only retry if the original caller
  exceeded the boundary even when aligned. The padding is outside the callable
  body; accept only after measuring the new final layout. Count this retry
  against the same bounded trial budget. If the unoutlined baseline cannot be compiled,
  retry the established O0275 path. No speculative state or diagnostic may
  escape a discarded trial.
- Keep linked units, hosted targets, CPUs without a modeled instruction
  cache and optimizer-off/SIZE builds on their established pipeline.
- Retain the winning generator alongside its bytes so diagnostics and listings
  describe the artifact actually emitted. Each trial uses a fresh generator
  and a freshly bound semantic model.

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

Reference: [Intel, Optimizations for Intel's 32-Bit Processors, 242816-000](https://kib.kiev.ua/x86docs/Intel/Intel-OptimGuide/242816-000.pdf), cache line sizes and alignment, and [LLVM Machine Function Splitter RFC](https://lists.llvm.org/pipermail/llvm-dev/2020-August/144012.html)
describes the instruction-cache motivation for moving cold blocks out of hot
functions. The PB implementation uses its existing extraction mechanism;
no LLVM implementation code is reused.

## Implementation

`LayoutAwareOutlining.Run` supplies the target-neutral decision to consumers
with a known byte span and boundary. It uses exactly the O0275 extraction
and legality checks. For an unknown load phase the possible entry offsets
are an arithmetic progression: if the load alignment divides the boundary,
a span fits in all phases precisely when its length is at most the load
alignment minus the entry residue. No overflowing end-address addition or
IR-instruction-to-byte conversion is needed.

`CodeGenerator.CompileLayoutAwareDos` is used by the standalone DOS command
line, including listings. It defers static O0275 while building its baseline,
collects eligible region identities from the final SSA, and builds an
independent image for each proposed extraction. Final assembler labels
measure the caller after frame emission, scheduling and relaxation. A helper
must actually survive routing and emission. Each accepted trial becomes
the next baseline; the earlier accepted callers must still fit in the
new image. A failed trial cannot invalidate the previous artifact. The
budget is eight candidate/placement trials per artifact.

For a short enough source caller whose entry shifted during relaxation, a
single measured padding retry may recover the fit. Padding is inserted before
the callable entry, and its final address is checked again. It is not a
substitute for extraction when the original size already fit the boundary
at an aligned address.

Real-mode DOS has no pages and every valid standalone image is already
restricted to one near segment. The native consumer therefore uses the
instruction-cache objective; the generic measured-span API also covers page
and segment boundaries for consumers supplying those facts. Hosted writers,
linked units, older CPUs and optimizer-off/SIZE builds do not guess a
placement and retain O0275's established behavior.

The native tests execute both sides of a candidate and inspect the final
measured caller; all advertised dialects in both optimizer modes also check
that a target without geometry produces exactly the established artifact.
Full historical-oracle verification remains the repository's slow gate.
