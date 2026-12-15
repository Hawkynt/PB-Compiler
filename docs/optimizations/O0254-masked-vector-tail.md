# O0254 — Masked vector tail

| | |
|---|---|
| **Status** | ✅ Implemented (AVX-512BW packed 16-bit kernel; native execution not verified) |
| **Stage** | Emitter |
| **Source** | `Runtime/DosRuntime.Packed.cs`, `Runtime/RuntimeTarget.cs`, `Asm/Assembler.Simd.cs` |
| **Tests** | `AutoVectorizeTests`, `AssemblerSimdTests`, `RuntimeTargetFeatureTests` |
| **Related** | [O0146](O0146-vector-tail.md), [O0026](O0026-auto-vectorization.md), [O0150](O0150-vector-compare-select.md) |
| **Split from** | [O0146](O0146-vector-tail.md) |

## Requirements (MoSCoW)

- **Must:** for an eligible packed 16-bit kernel on AVX-512BW, execute the remainder in one vector operation, with only the first `n MOD 32` words loaded from each source and stored to the destination.
- **Must:** skip the tail on a zero remainder; never read or write inactive lanes, including at the end of an allocation.
- **Must:** preserve per-word wrapping, the checked-kernel preflight, and optimizer-off behavior. AVX-512F alone lacks the required word operations and uses the narrower AVX2 kernel.
- **Should:** retain the existing scalar remainder on targets without fault-suppressing word loads and stores.
- **Could:** add safe emulated masks on narrower targets once a profitable strategy exists.
- **Won't:** broaden O0026's constant-trip loop recognition (variable-trip recognition belongs to O0146/O0074), or introduce overlapping memory accesses.

## Behavior

Given an eligible loop of 32 + r elements on AVX-512BW, when optimized for speed, then the packed kernel handles one full vector and, for r in 1..31, one masked vector. The runtime calculates k1 = (1 << r) - 1; bit j is set exactly when j < r. Both sources use zeroing VMOVDQU16 loads; the result uses a merging VMOVDQU16 memory store. The packed operation itself can be unmasked because all six operations are lane-local and non-trapping.

Given an exact multiple of 32 or zero elements, then the tail performs no memory accesses. Given a target without AVX-512BW, or an unrecognized loop, then the existing narrower/scalar path remains available.

```basic
$CPU 80586 AVX512BW
$OPTIMIZE SPEED
DIM i%, a%(0 TO 64), b%(0 TO 64), c%(0 TO 64)
FOR i% = 0 TO 64
  c%(i%) = a%(i%) + b%(i%)
NEXT
```

## Verification

Intel's [instruction set reference](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html) (KMOVD, VMOVDQU16, EVEX) defines the encodings and fault-suppressing word mask. No external implementation code is reused. The existing DOSBox runner executes MMX, not AVX-512; native AVX-512 execution requires a suitable protected-mode environment and remains separate from encoding tests.
