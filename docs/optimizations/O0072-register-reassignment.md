# O0072 — Register reassignment (breaking AX serialization)

| | |
|---|---|
| **Status** | ✅ Implemented (routed machine IR; bounded storage independence) |
| **Source** | `Backend/MachineScheduler.cs`, `LivenessAnalysis.cs`, `LinearScanAllocator.cs`, `MachineEmitter.cs`, `CodeGen/CodeGenerator.Backend.cs` |
| **Gate** | x86 machine pipeline; additional storage independence under optimized SPEED |
| **Verified by** | `O0072RegisterReassignmentTests`, `LinearScanAllocatorTests`, `BackendDialectDifferentialTests`, `OptimizeSpeedCorpusTests` |
| **Stage** | Machine IR / assembler boundary |
| **Related** | [O0038](O0038-instruction-scheduling.md), [O0058](O0058-386-register-allocation.md), [x86 back end](../X86-BACKEND.md) |

## Requirements

- **Must:** represent independent scalar values by independent virtual registers, schedule
  before allocating, and allocate overlapping live ranges to different physical registers.
  The existing x86 machine pipeline owns these operations, including ABI constraints,
  spill handling and register aliases.
- **Must:** for optimized SPEED code, permit interleaving across proven disjoint frame
  accesses and distinct ordinary scalar global cells; retain ordering for overlapping, indirect, unproven or implicit memory accesses.
  The proof must account for access width and displacement (wide values can span slots).
- **Must:** preserve flag, register, call and control-flow dependencies and the existing
  register-pressure guard. Leave size/default and optimizer-off scheduling unchanged.
- **Must:** encode from the final allocation using the existing assembler, not by patching
  accumulator opcodes or moving fixups by hand.
- **Should:** demonstrate distinct physical registers for overlapping independent chains,
  and preserve observable output in both optimizer modes across supported dialects.
- **Must:** for module-global word scalars, consume the code generator's resolved storage
  identity; two spellings resolving to the same symbol must remain dependent. Runtime cells,
  arrays, nonzero offsets and unrecognized names stay conservative.
- **Could:** extend memory independence to other storage classes with explicit alias proof.
- **Won't:** rename ABI-pinned physical registers, infer independence from global symbol
  spelling alone, or add a second allocator at the byte-stream level.

## Observable behavior

Given two independent word chains over disjoint frame cells, when selected machine
instructions are scheduled for SPEED and allocated, then both loads can issue before
the arithmetic, and the two live values occupy different word registers.

Given two word chains over ordinary global cells with distinct codegen-supplied storage
identities, when scheduled for SPEED, then their loads can issue together. If the names
resolve to the same storage or have no proof, then the store/load order remains.

Given the same chains with an overlapping store/load, an unknown indexed address,
or optimization disabled, when scheduled, then the original memory dependence remains.

Given an allocated non-AX value, when its arithmetic is emitted, then the assembler
chooses the appropriate register encoding and resolves subsequent labels normally.

## Motivation and scope

The historical scalar emitter serializes work through AX. A final-byte scheduler
cannot rename an accumulator lifetime without liveness information or re-encoding
instructions such as `ADD AX,imm` into their ModR/M equivalents. The routed x86
back end already has the required virtual-register representation, liveness analysis,
linear-scan allocator and symbolic assembler emission. O0072 uses that subsystem
rather than inventing a second one. The direct/opaque path remains conservative.

Reference: Intel 8086 Family User's Manual (1979), instruction set reference;
the existing repository implementation and tests are the implementation reference.
No external code is imported.
