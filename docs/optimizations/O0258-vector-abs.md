# O0258 — Packed absolute value

| | |
|---|---|
| **Status** | 🟡 Implemented; genuine-oracle coverage of the vector path pending (`PACKABS.BAS` lacks the `$OPTIMIZE SPEED`/SIMD `$CPU` gate) |
| **Stage** | IR middle end and DOS runtime |
| **Source** | `Ir/Passes/PackedLoopVectorization.cs`, `Backend/RuntimeAbi.cs`, `Runtime/DosRuntime.Packed.cs` |
| **Gate** | `$OPTIMIZE SPEED`, declared SIMD target, proven in-place word-array loop |
| **Verified by** | `AutoVectorizeTests`, `BackendDialectDifferentialTests`, `tests/diff/PACKABS.BAS` (scalar path only) |
| **Related** | [O0249](O0249-branchless-abs.md), [O0150](O0150-vector-compare-select.md) |
| **Split from** | [O0150](O0150-vector-compare-select.md) |

## Current coverage

O0150 implements wrapping signed-word absolute value with the MMX/SSE2 mask sequence. Dedicated SSSE3 instruction selection remains separate.

## The idea

A loop that takes the absolute value of every element — a branch per element
today — becomes a packed sequence: on SSSE3 the `PABSW` instruction, and on
plain MMX/SSE2 the mask form `mask = PSRAW(x, 15)`, `(x XOR mask) - mask`, which
is the vector transcription of the scalar three-instruction idiom.

## Applies to

```basic
$CPU 80586 MMX
$OPTIMIZE SPEED
DIM a%(0 TO 999), i%
FOR i% = 0 TO 999
  IF a%(i%) < 0 THEN a%(i%) = -a%(i%)
NEXT
```

## What it needs

- The same recognizer as [O0249](O0249-branchless-abs.md), applied to a loop
  body rather than a statement.
- The `-32768` lane: its absolute value wraps to itself, which is what both the
  scalar branch form and the mask form produce — so the vector result stays
  byte-identical to the scalar loop.

## Requirements (MoSCoW)

- **Must:** recognize a counted, ascending, unit-step loop over the same near signed
  INTEGER element in the test, negation and store. Under SPEED and a SIMD target,
  replace it with a packed kernel; preserve the final counter and all other memory.
- **Must:** retain scalar execution when the optimizer is off, the target lacks
  SIMD, the trip is too short, or checks/side effects prevent the rewrite.
  Conservatively keep ABS scalar throughout a module that arms overflow checking.
- **Must:** preserve every 16-bit result including `&H8000`, and never read or write
  beyond the loop's elements. Release MMX state before returning.
- **Should:** use PABSW on SSSE3, the arithmetic sign-mask sequence on MMX/SSE2,
  and a scalar remainder for incomplete vectors. Keep the kernel in its own runtime
  trim section; a full unoptimized runtime provides only its branchful scalar fallback.
- **Could:** use wider VEX/EVEX packed instructions where supported.
- **Won't:** speculate checked negation or vectorize arbitrary conditional stores.

## Observable behaviour

- Given mixed negative, zero and positive words including -32768, when an eligible
  loop runs with SPEED and MMX, then the output and final counter equal the scalar
  build, including an incomplete final vector and untouched surrounding elements.
- Given SSE2 or SSSE3, when the same loop is compiled, then the emitted kernel
  uses the corresponding XMM mask or PABSW instructions.
- Given no SIMD, no SPEED, a short loop, a different destination, or checked
  negation, when the loop is compiled, then no packed absolute-value kernel is called.

Instruction semantics: [Intel SDM, instruction set reference](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html),
PABSW, PSRAW, PXOR and PSUBW. The implementation uses the repository's existing
assembler and packed-loop ABI, not external implementation code.
