# O0376 — Instruction-TLB-aware placement

| | |
|---|---|
| **Status** | ✅ Implemented (native i386/x64 executable SPEED placement) |
| **Stage** | Layout |
| **Source** | `Backend/X86Native/InstructionTlbPlacement.cs`, `X86NativeCompiler` (`GenerateWithInstructionTlbPlacement`), `CodeGen/TargetCost.cs`, `pbc/Driver.cs` |
| **Gate** | optimized SPEED native ELF executables with known text offset |
| **Verified by** | `InstructionTlbPlacementTests`, existing `NativeBatteryTests` and dialect oracle gates |
| **Related** | [O0374](O0374-hot-page-packing.md), [O0377](O0377-icache-set-aware-placement.md), [O0174](O0174-target-cost-models.md) |

## The idea

Keep mutually active blocks within **fewer instruction-TLB entries**. A hot loop
spread across many pages costs a TLB miss per page even when every page is
resident, and the TLB is far smaller than the cache.

## What it needs

- The TLB geometry from the target model
  ([O0174](O0174-target-cost-models.md)) — entry count and page size.
- The same placement machinery as [O0374](O0374-hot-page-packing.md), with a
  different granularity: TLB pressure counts *distinct pages simultaneously
  active*, not total pages touched.
- Real-mode DOS has no paging and no TLB, so this applies only to the hosted
  back ends or to a protected-mode target.

## Specification

- **Must:** apply only to optimized SPEED native Linux i386/x64 executables; real-mode,
  non-paged targets, relocatable outputs and disabled optimization retain their existing placement.
- **Must:** preserve entry, CFG edges, phi copies, instruction order within each block and
  symbolic fixups. Do not reorder functions with opaque control flow or address-taken blocks.
- **Must:** measure the union of instruction pages for each reachable natural loop from actual
  emitted block byte ranges (including control-flow stubs), including the ELF text start offset.
  A block spanning a page boundary contributes both pages; empty blocks contribute none.
- **Must:** compare candidate and baseline using the hosted target model (4 KiB pages and a
  representative 32-entry instruction TLB, not a claim about every host CPU). Prefer fewer
  entries beyond capacity, then fewer distinct pages. Accept only if no measured loop gets
  worse and at least one improves; ties retain the original layout.
- **Should:** group blocks of each top-level natural loop at their first original occurrence,
  keeping their relative order; use the existing natural-loop analysis and native branch emitter.
  Re-emit at most once to measure real candidate offsets. No padding or page alignment is added.
- **Could:** refine with measured profiles and nested-loop candidate generation later.
- **Won't:** simulate cache sets, replacement policy, huge pages or OS paging behaviour; claim
  measured hardware miss reductions from the static metric.

### Acceptance behaviour

Given a loop whose blocks occupy separate pages because unrelated code separates them,
when compiling a SPEED native executable, then place the loop together if the actual
distinct-page count improves without worsening another loop. Given a small already-local loop,
an opaque function or disabled placement, then preserve its existing order. Given a block
ending exactly on a page boundary, then do not count the following page. Given either
optimizer mode, then observable BASIC output must agree with the existing oracle.

### References

- Intel 64 and IA-32 Architectures Optimization Reference Manual, instruction translation
  hierarchy: https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html
- LLVM BOLT HFSort+ (Apache-2.0 with LLVM exception), conceptual reference for instruction
  TLB locality: https://llvm.org/docs/BOLT.html. No upstream implementation code is reused.
