# O0142 — Non-temporal stores

| | |
|---|---|
| **Status** | 🟡 Partial — array allocation zero fills implemented; explicit fill loops pending |
| **Stage** | Emitter |
| **Source** | `DosRuntime.Arrays.cs`, `DosRuntime.Targeting.cs`, `Assembler.Simd.Targeting.cs`, `TargetCost.cs` |
| **Tests** | `NonTemporalStoreTests.cs` (encoding, target gates, legacy execution) |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0141](O0141-access-clustering.md), [O0174](O0174-target-cost-models.md) |

## Requirements

- **Must:** with optimization and SPEED enabled, an explicitly SSE-capable DOS
  target may stream sufficiently large zero fills of runtime-owned array RAM.
  Use SSE1 MOVNTPS (a bitwise 16-byte store), not MMX, which aliases x87.
- **Must:** consult the target cost model. Use a conservative 32 KiB minimum
  (twice the representative Pentium III 16 KiB L1 data cache), not a claim
  about the actual host's cache size.
- **Must:** peel ordinary byte stores until ES:DI is 16-byte aligned; the
  real-mode segment base is paragraph-aligned. Stream only complete vectors,
  issue SFENCE before the ordinary tail or return, and preserve borrowed XMM0
  and all existing allocator ABI guarantees.
- **Must:** zero-length, small, non-SSE, optimizer-off and non-SPEED fills
  retain the ordinary store path. Do not change arbitrary-address memset,
  MMIO, startup BSS or other targets.
- **Should:** keep the existing allocation bounds and zero-elision proofs;
  do not introduce new dependencies.
- **Could:** extend to proven ordinary-memory loop fills once the corresponding
  IR recognition supports them.
- **Won't:** infer SSE from a CPU generation alone or claim a measured cache win
  on hardware which cannot execute these instructions.

## Observable behaviour

Given a large dynamically allocated array on an SSE SPEED target, when its
storage is initialized, then the aligned bulk is written with MOVNTPS and
ordered by SFENCE, while every byte (including head and tail) is zero.
Given smaller allocations or a target without the feature or optimization
permission, when the same allocator runs, then ordinary stores are used.
Given an allocation subsequently read or grown with REDIM PRESERVE, its
initial values and preserved contents are unchanged.

The old direct emitter's INTEGER loop-fill recognition was retired (see
[O0240](O0240-stosd-loop-fill.md)); the current IR library recognizer handles
byte loops. The initial streaming consumer is therefore the runtime-owned
array zeroer, not arbitrary explicit word-fill loops.

## References

- Intel, [IA-32 instruction set reference](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html),
  MOVNTPS and SFENCE: alignment, write-combining semantics and ordering.
- Intel, [Architecture Optimization Reference Manual](https://download.intel.com/design/PentiumII/manuals/24512701.pdf),
  streaming stores and Pentium III cache characteristics.
- Independently implemented from the instruction specification; no external
  implementation code is reused.

DOSBox cannot execute the SSE path; native instruction encodings and control
flow are checked separately from the legacy execution oracle.
