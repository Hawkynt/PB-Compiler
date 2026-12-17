# O0147 — Vector width chosen by cost model

| | |
|---|---|
| **Status** | ✅ Implemented for constant-trip packed INTEGER kernels |
| **Source** | `CodeGen/TargetCost.cs` — `ChoosePackedIntegerWidth`; `Ir/Passes/PackedLoopVectorization.cs`; `Runtime/DosRuntime.Packed.cs` |
| **Verified by** | `TargetCostTests`, `AutoVectorizeTests`, `O0308ArrayPreflightTests` (wider widths encoding-tested; MMX execution oracle) |
| **Stage** | Native IR + emitter policy |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0174](O0174-target-cost-models.md), [O0130](O0130-trip-count-versioning.md) |

## Specification

**Must:** Under the existing O0026 optimizer and SPEED gates, choose a legal
packed INTEGER width independently for every recognized constant-trip loop.
Keep the existing legality checks, scalar remainder, checked-overflow preflight
and scalar fallback. No optimization or ISA permission is inferred from the
host. AVX512F alone does not permit the 512-bit word arithmetic: AVX512BW is
required. AVX2 implies SSE2; MMX is used on MMX-only targets, avoiding x87 state
transitions when an XMM or wider register is available.

**Must:** Price each candidate with a deterministic relative cost, not a claim
of measured cycles. For width 8/16/32/64 bytes respectively, use a fixed
transition/setup charge of 4/0/5/10 and a whole-vector cost of 7/7/8/10.
The latter includes the increasing footprint of the vector working set;
the 64-byte setup charge also models potential frequency effects. Charge five
units per scalar remainder element. Minimize
`setup + floor(trips / lanes) * vectorCost + (trips % lanes) * 5`,
where lanes = width / 2. Prefer the narrower width on ties. The model
returns zero when no candidate fits: at least eight trips and one full vector,
or at least 32 trips and two full vectors for a checked loop. Keep unknown
trip counts scalar. Use wide-register cleanup after executing AVX vectors.

**Should:** Preserve the existing runtime call ABI and reuse the packed kernels;
trim unused width variants from optimized executables.

**Could:** Calibrate these relative costs against specific microarchitectures
when the target model can identify them.

**Won't:** Add runtime CPU detection, variable-trip versioning or new loop
shapes. The current kernels have no vector spills: one live result register plus a
second unaligned-load scratch for legacy SSE2. The footprint charge is a
conservative proxy, not a spill estimator.

## Observable behavior

- Given an AVX512BW target and 20 trips, when optimized for speed, then the
  loop selects YMM, not ZMM, and handles four scalar elements.
- Given the same target and eight trips, the cost query selects XMM; the
  earlier full unroller may eliminate such a short loop. A surviving 24-trip
  loop selects XMM and a 64-trip loop selects ZMM. Different loops in one
  executable may use different widths.
- Given AVX512F without BW, then no 512-bit word kernel is selected.
- Given an MMX-only target, then eligible loops use MMX and EMMS.
- Given a checked loop, then the selected width still requires two full
  vectors and the preflight retains the original error behavior.
- Given no SIMD, a short loop, or optimization disabled, then the existing
  scalar path is retained. Observable output must equal the scalar oracle.

## References

- [LLVM loop vectorizer documentation](https://llvm.org/docs/Vectorizers.html)
  (cost-based vector factor; Apache-2.0 with LLVM exception).
- [GCC x86 options](https://gcc.gnu.org/onlinedocs/gcc-15.1.0/gcc/x86-Options.html)
  (vector width preference and AVX/SSE cleanup).
- Intel 64 and IA-32 Architectures Optimization Reference Manual, AVX/SSE
  transitions; Intel instruction reference, VPADDW (AVX512BW).
  These are behavioral references; no external implementation code or
  measured timing tables are imported.
