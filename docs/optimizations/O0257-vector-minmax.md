# O0257 — Packed min/max

| | |
|---|---|
| **Status** | 🟡 Partial — implementation and regressions added; full oracle verification pending |
| **Source** | [`PackedLoopVectorization.MinMax.cs`](../../PowerBasic.Compiler/Ir/Passes/PackedLoopVectorization.MinMax.cs), [`DosRuntime.PackedMinMax.cs`](../../PowerBasic.Compiler/Runtime/DosRuntime.PackedMinMax.cs) |
| **Tests** | [`PackedMinMaxTests.cs`](../../PowerBasic.Compiler.Tests/Ir/PackedMinMaxTests.cs), [`PackedMinMaxExecutionTests.cs`](../../PowerBasic.Compiler.Tests/CodeGen/PackedMinMaxExecutionTests.cs), [`PackedMinMaxKernelTests.cs`](../../PowerBasic.Compiler.Tests/CodeGen/PackedMinMaxKernelTests.cs) |
| **Stage** | Emitter |
| **Related** | [O0248](O0248-branchless-minmax.md), [O0145](O0145-vector-reduction.md), [O0119](O0119-reduction-recognition.md) |
| **Split from** | [O0150](O0150-vector-compare-select.md) |

## Current coverage

The per-lane signed/unsigned word min/max subset is implemented by O0150. Wider lane types and min/max reductions remain separate.

## The idea

`PMAXSW`/`PMINSW` (and the byte/unsigned variants) compute a per-lane min or max
in one instruction. A min/max **reduction** loop then vectorizes with a packed
accumulator and one horizontal combine, exactly like a sum
([O0145](O0145-vector-reduction.md)).

## Applies to

```basic
$CPU 80586 MMX
$OPTIMIZE SPEED
DIM a%(0 TO 999), i%, m%
FOR i% = 0 TO 999
  IF a%(i%) > m% THEN m% = a%(i%)
NEXT
```

```asm
Top:
    movq    mm0, [si]
    ; SSE: pmaxsw mm1, mm0; MMX-only: compare and mask
    add     si, 8
    ...
    ; then fold the four lanes
```

## Acceptance contract

- Must: recognize signed/unsigned integer compare-select min/max only when the
  selected values are exactly the compared values; reject other comparisons.
- Must: preserve the initial scalar accumulator, the final induction variable,
  signedness, ties, extrema, and the scalar remainder. Never read beyond the
  original iteration range.
- Must: require a constant positive unit-stride trip count, a proven contiguous
  near array range, no observable side effects or checks, and SPEED with SIMD.
  Otherwise retain scalar execution.
- Must: use PMINSW/PMAXSW for signed words on SSE-capable targets; original MMX
  does not support these opcodes and needs a compare-and-mask equivalent.
- Should: support byte/unsigned variants where lane width and comparison
  signedness are proven. Use an appropriate native opcode or equivalent mask.
- Could: select wider vectors when the target supports the required lane ISA.
- Won't: reassociate floating-point reductions or speculate trapping loads.

Given an observable loop with a non-vector-multiple count and values on both
sides of zero, when compiled with SPEED, then its output must equal the scalar
OFF build, including the seed and final counter. Given a CPU without SIMD, a
short loop, or a non-min/max select, then no packed min/max call is emitted.

Instruction reference: [Intel SDM: PMINSW](https://intel.github.io/SDM/instruction/PMINSB-PMINSW.html)
and [PMAXSW](https://intel.github.io/SDM/instruction/PMAXSB-PMAXSW-PMAXSD-PMAXSQ.html).
The implementation is original and uses the existing runtime and assembler.

## Implementation

- Recognize a single accumulator updated by a compare/select or a conditional
  branch, including a proven equivalent reload on the winning branch.
- Reuse the counted-loop and affine-address proofs to reject unknown ranges,
  non-contiguous accesses, side effects, and overflowing counters.
- Preserve the original seed and final counter. Fold only real vector lanes,
  followed by the remaining scalar elements.
- Select signed word and unsigned byte min/max instructions on SSE-capable
  targets; use a signed compare and mask for the remaining byte/word variants
  (bias unsigned lanes by their sign bit when necessary). Use AVX2 where
  available and AVX-512 only with the required BW feature.
- Min/max is **associative and commutative** for these integers. This makes
  reassociation exact, without implementing general reductions from O0119/O0145.

The IR regressions cover matching and conservative fallback; the PB 3.6
execution fixtures compare optimized and unoptimized output under DOSBox-X and
check SSE2 instruction selection. Portable BASIC fixtures check exact known
answers and byte-identical output in both modes across every advertised dialect.
The runtime fixtures exercise all four lane types, seeds, tails, stack restoration,
and legal SSE2/AVX2/AVX-512 encodings. Execution against original dialect binaries
and wider-vector hardware remains to be verified.
