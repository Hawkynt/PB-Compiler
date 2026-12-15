# O0257 — Packed min/max

| | |
|---|---|
| **Status** | ⬜ Planned |
| **Stage** | Emitter |
| **Related** | [O0248](O0248-branchless-minmax.md), [O0145](O0145-vector-reduction.md), [O0119](O0119-reduction-recognition.md) |
| **Split from** | [O0150](O0150-vector-compare-select.md) |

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

## What it needs

- The min/max recognizer ([O0248](O0248-branchless-minmax.md)) and the reduction
  classifier ([O0119](O0119-reduction-recognition.md)).
- Min/max is **associative and commutative**, which is what makes the lane split
  and the horizontal fold exact — the same argument as the sum reduction.
- Signed/unsigned instruction selection by element type; `PMAXSW` is signed-word
  only, so byte and unsigned forms need the SSE2 variants or a mask sequence.
