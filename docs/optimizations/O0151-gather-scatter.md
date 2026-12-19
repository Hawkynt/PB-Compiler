# O0151 — Gather and scatter selection

| | |
|---|---|
| **Status** | ✅ Implemented — flat x64 AVX2 byte-index dword gather (scatter: [O0259](O0259-scatter-stores.md)) |
| **Stage** | Emitter |
| **Source** | `Ir/Passes/PackedLoopVectorization.Gather.cs`, `Backend/IrBackendModule.cs`, `Backend/X86Native/X86NativeCompiler.Gather.cs`, `Backend/X86Native/X86Assembler.Gather.cs` |
| **Tests** | `GatherSelectionTests` (selection, rejection, opcode/guard encoding and source-level output) |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0144](O0144-interleaved-access-vectorization.md), [O0172](O0172-loop-dependence-analysis.md), [O0174](O0174-target-cost-models.md) |
| **Split into** | [O0259](O0259-scatter-stores.md) |

## Specification

Indirect lookup can use AVX2 VPGATHERDD in flat x64 code. AVX-512 CPUs
can use the same AVX2 path when they expose AVX2 and the operating system
enables its register state. The DOS real-address target cannot execute VEX
gather; i386, DOS and other targets keep the scalar loop.

```basic
DIM i%, src(0 TO 999) AS BYTE, pal&(0 TO 255), dst&(0 TO 999)
FOR i% = 0 TO 999
  dst&(i%) = pal&(src(i%))
NEXT
```

Must: under SPEED, recognize a constant-trip, single-body loop with an
unsigned byte index stream, a 256-entry or larger dword lookup table and
a contiguous dword destination in distinct, statically allocated arrays.
Prove all accessed offsets lie inside those arrays. Preserve the final
counter, all observable stores and the exact dword bit patterns. Reject
side effects, unknown addresses, aliasing, unproven checks and unsupported
element widths. In particular a word lookup must not silently read a
dword across the end of its allocation.

Must: guard the AVX2 path by CPUID (including maximum leaf, AVX, OSXSAVE
and AVX2) and XGETBV (XMM and YMM state enabled). Use the scalar kernel
if unavailable, and a scalar tail for a partial vector. The gather mask
must be restored before each gather, since the instruction clears it.

Should: require at least 256 iterations under SPEED to amortize the
feature probe and gather setup; this is a conservative static policy,
not a measured claim of universal gather superiority. SIZE, balanced and
unoptimized builds do not select the kernel.

Could: extend to other proven in-range index types and wider lanes after
measuring profitability.

Won't: select scatter stores here (O0259); duplicate scatter indices
have observable ordering. Never discard an in-loop bounds or overflow
check merely to enable vectorization.

## Observable behavior

- Given a qualifying long loop in flat x64 SPEED code, when selected,
  then one guarded gather kernel replaces it and the final counter is unchanged.
- Given repeated indices, including 0 and 255, and a non-multiple of eight
  trips, when executed, then every output equals the scalar lookup.
- Given a short loop, a signed index, an undersized table, overlapping
  storage, a checked body or an unsupported target, when selected, then
  the original scalar loop is retained.

## References

- Intel 64 and IA-32 Architectures Software Developer's Manual, volume 2:
  VPGATHERDD/VPGATHERQD, VPMOVZXBD, CPUID and XGETBV; Type 12 exceptions
  and VSIB addressing. https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html
- uops.info measured VPGATHERDD throughput varies across microarchitectures:
  https://uops.info/html-instr/VPGATHERDD_YMM_VSIB_YMM_YMM.html

Instruction encodings and behavior are derived independently from the
instruction specification; no external implementation code is reused.
