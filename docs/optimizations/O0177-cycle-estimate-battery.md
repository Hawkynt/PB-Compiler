# O0177 — Cycle-estimate assertions in the optimization battery

| | |
|---|---|
| **Status** | ✅ Implemented (test infrastructure; supported static scalar and native loop cost estimates) |
| **Stage** | Test architecture |
| **Source** | `PowerBasic.Compiler.Tests/CodeGen/OptimizationBatteryTests.cs`, `OptimizationBatteryCycles.cs`, `OptimizationBatteryNative.cs`, `OptimizationBatteryNativeMetrics.cs`; `CodeGen/TargetCost.cs` |
| **Verified by** | `OptimizationBatteryCycleTests`, `OptimizationBatteryNativeTests`, `OptimizationBatteryTests`, `tests/optimize/CYCLES.BAS` and its golden output |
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

## Scenario configuration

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
supported by this static estimate. The unoptimized BASIC arithmetic path may
use x87: decode its real/integer loads, stores and basic arithmetic, and price
those using the shared coprocessor cost model (including conversion costs).
Unsupported x87 forms must still decline. FWAIT is charged only for its
serial instruction overhead, since the preceding x87 instruction is already
charged in full.

Representative x87 timing ranges: [80x87 instruction timing table](https://www2.math.uni-wuppertal.de/~fpf/Uebungen/GdR-SS02/opcode_f.html).
As with the existing multiply/divide figures, estimates are rounded class
costs rather than exact operand-dependent hardware timings.

**Must:** given an optimized and unoptimized procedure, the assertion
`estimated-cycles-better-than-unoptimized` succeeds only for a strictly
smaller estimated cycle sum; `estimated-cycles<= N` permits equality.
Report both estimates on comparison failure. A larger byte count alone
does not fail a cycle assertion. No wall-clock timing is involved.

**Must:** retain the existing instruction and byte assertions, roadmap
reporting, and golden output checks in both optimizer modes. Target-specific
DOS variants also use the existing golden output.

**Should:** broaden the native instruction subset and use more detailed O0174
cost queries as they land. The target model is the single source of prices;
the harness determines encoding boundaries and counts work.

**Could:** add dynamic trip-count and dependency/port-aware estimates.

**Won't:** claim that a static serial sum predicts real elapsed cycles,
cache misses, branch probabilities, execution of callees, or vector
throughput. Static conditional transfers are priced as taken and each
encoded instruction is counted once, not once per dynamic iteration. The
exception is the emitter's constant-count frame clear (`MOV CX, n; XOR AX, AX;
REP STOSW`), which charges the known number of memory writes. Arbitrary
repeat counts remain unsupported.

Encoding reference: Intel 64 and IA-32 Architectures Software Developer's
Manual, Vol. 2, chapter 2 (instruction format), and Intel 8086 Family
User's Manual, instruction encoding tables. Only factual encodings are
used; no third-party implementation or dependency is imported.


## Native x64 scenario contract

**Must:** the names `x86-64-sse2`, `x86-64-avx2`, and `x86-64-avx512`
select the real hosted x64 backend, with an explicit feature floor and a
128-, 256-, or 512-bit vector budget respectively. Both builds use the same
source and target; only the optimizer gate changes. Do not silently route a
native scenario through DOS. The hosted pipeline currently does not generate
SIMD loops from BASIC; a roadmap expectation may therefore remain unmet.
The profile supplies the feature budget; it does not manufacture a vectorizing
compiler pass or imply that a machine with that ISA executes at one fixed rate.

**Must:** given a single, non-nested natural loop, inspect its final emitted
machine instructions at the backend's IR block labels. `vectorized-loop`
requires a packed arithmetic operation inside that loop, not an instruction
elsewhere in the image. `no-scalar-main-loop` additionally requires that no
other natural loop survives in the procedure (the initial implementation is
intentionally conservative about scalar tails). `@require vector-width N`
requires both a compatible profile and observed packed arithmetic of width N.
`present vpaddd` (or `paddd`, `vpaddw`, `paddw`) checks the actual decoded
instruction, not raw byte substrings. Unknown requirements are errors.

**Must:** for a simple loop body with unmasked packed operations all of one
element size and width, `max-loads-per-iteration N` compares the number of
memory-reading machine instructions (including folded memory operands) per
logical scalar element, dividing the number in one vector body by its lane
count. For `estimated-throughput-better-than-unoptimized`, compare static
serial body cost per logical element against the one-loop unoptimized body.
Use shared `TargetCost` prices, not wall-clock timing; report the normalized
costs. This is a conservative throughput proxy, not a port or dependency model.
Reject unsupported instructions, nested/ambiguous loops, internal machine
control-flow labels, predicated/broadcast vectors, and calls rather than
reporting an invented estimate. Initial packed decoding covers the unmasked
integer add and unaligned move forms; AVX-512 means AVX512F, not the optional
BW/VL extensions. A packed arithmetic instruction uses the shared scalar ALU
price as a coarse per-instruction proxy; memory-reading and memory-writing
operands use the shared scalar memory access price. Width changes the number
of elements covered, not a fictional frequency or port estimate.

**Must:** native golden execution uses the same native compilation product,
where the x64 Linux host is available. The original DOS and all-dialect
differential checks remain unchanged. Actual AVX/AVX-512 execution requires a
suitable host; unsupported hardware is not a successful oracle check.

Reference: Intel instruction reference for
[PADDB/PADDW/PADDD/PADDQ](https://intel.github.io/SDM/instruction/PADDB-PADDW-PADDD-PADDQ.html),
and Intel [optimization reference manuals](https://www.intel.com/content/www/us/en/developer/articles/technical/intel64-and-ia32-architectures-optimization.html).
An ISA feature floor is not a microarchitecture; the existing P6 scalar
model is used as a deliberately coarse x64 proxy until the target-cost
infrastructure grows distinct modern-core models.
