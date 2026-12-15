# O0177 — Cycle-estimate assertions in the optimization battery

| | |
|---|---|
| **Status** | 🟡 Partial (scalar cycle-estimate battery; native SIMD throughput and loop assertions remain planned) |
| **Stage** | Test architecture |
| **Source** | `PowerBasic.Compiler.Tests/CodeGen/OptimizationBatteryTests.cs`, `OptimizationBatteryCycles.cs`, `CodeGen/TargetCost.cs` |
| **Tests** | `OptimizationBatteryCycleTests`, `OptimizationBatteryTests` |
| **Related** | [O0174](O0174-target-cost-models.md), [O0129](O0129-unroll-factor-cost-model.md), [O0147](O0147-vector-width-cost-model.md) |

## Why it belongs in this list

Every planned optimization above is judged by a battery that today asserts
**instruction patterns and sizes**. On an 8086 that measure lies:

- `IMUL` (~120 cycles) against a three-instruction shift/add chain (~10) — the
  chain is *larger* and far faster ([O0078](O0078-multiply-decomposition.md));
- a two-byte `JMP` that is *taken* flushes the prefetch queue and costs more
  than several bytes of fall-through code;
- a memory operand folded into an ALU op removes an instruction but not a bus
  cycle.

So "smaller than unoptimized" is the wrong assertion for half of the planned
work, and passing it would mean rejecting correct optimizations.

## What it needs

A per-target scenario configuration and richer assertions:

```text
8086-speed   386-speed   pentium-speed   p6-speed
x86-64-sse2  x86-64-avx2 x86-64-avx512   generic-size
```

```basic
' @target   x86-64-avx2
' @require  vector-width 256
' @assert   present vpaddd
' @assert   vectorized-loop
' @assert   no-scalar-main-loop
' @assert   max-loads-per-iteration 0.25
' @assert   estimated-throughput-better-than-unoptimized
```

- an **estimated-cycle** model driven by the same tables as
  [O0174](O0174-target-cost-models.md) — the estimator and the optimizer's cost
  model must be the same data, or the tests validate a different compiler than
  the one that ships;
- the existing **byte-identical differential oracle** stays exactly as it is:
  cycle estimates judge quality, the oracle judges correctness, and neither
  substitutes for the other.


## Scalar battery contract

**Must:** given a scenario with `@target 8086-speed`, `386-speed`,
`pentium-speed`, `p6-speed` or `generic-size`, compile the whole source
with the selected CPU/objective in both optimization modes and evaluate that
scenario's procedure in those images. Unannotated scenarios retain their
original compilation. Unknown/duplicate target declarations are errors.

**Must:** given complete supported scalar instruction encodings, estimate
the serial cost of each instruction exactly once in the procedure extent.
Use the same multiply/divide/shift-add costs as `TargetCost`; price scalar
memory accesses and control transfers in that model too. Do not scan for
opcode byte patterns inside immediates or displacements. Given unknown or
truncated encodings, fail the assertion with the offending offset rather
than guessing a cost. Inline jump tables and variable-count shifts are not
supported by this static estimate.

**Must:** given an optimized and unoptimized procedure, the assertion
`estimated-cycles-better-than-unoptimized` succeeds only for a strictly
smaller estimated cycle sum; `estimated-cycles<= N` permits equality.
Report both estimates on comparison failure. A larger byte count alone
does not fail a cycle assertion. No wall-clock timing is involved.

**Must:** retain the existing instruction and byte assertions, roadmap
reporting, and golden output checks in both optimizer modes. Target-specific
DOS variants also use the existing golden output.

**Should:** extend the model to the native x64 SSE2/AVX2/AVX-512 targets once
a shared SIMD throughput model and native loop metadata are available.

**Could:** add dynamic trip-count and dependency/port-aware estimates.

**Won't:** claim that a static serial sum predicts real elapsed cycles,
cache misses, branch probabilities, execution of callees, or vector
throughput. Static conditional transfers are priced as taken and each
encoded instruction is counted once, not once per dynamic iteration.
Native target names and loop/vector assertions above remain unsupported
until their actual target and analysis are wired; they must not silently pass.

Encoding reference: Intel 64 and IA-32 Architectures Software Developer's
Manual, Vol. 2, chapter 2 (instruction format), and Intel 8086 Family
User's Manual, instruction encoding tables. Only factual encodings are
used; no third-party implementation or dependency is imported.
