# O0245 — Decode-width-aware scheduling

| | |
|---|---|
| **Status** | ✅ Implemented (conservative Pentium/P6 decode placement) |
| **Stage** | Assembler scheduling |
| **Source** | `Asm/Assembler.Schedule.cs`, `CodeGen/DecodePlacement.cs`, `CodeGen/TargetCost.cs` |
| **Gate** | Existing optimized standalone SPEED schedule, Pentium/P6 CPU tier |
| **Verified by** | `DecodeWidthScheduleTests`, `AssemblerScheduleTests`, `BackendDialectDifferentialTests` (execution pending) |
| **Related** | [O0092](O0092-encoding-selection.md), [O0038](O0038-instruction-scheduling.md), [O0174](O0174-target-cost-models.md) |
| **Split from** | [O0092](O0092-encoding-selection.md) |

## The idea

A superscalar front end decodes a limited number of instructions per cycle, and
only in certain length and complexity combinations. Arranging the instruction
mix so the decoders stay fed — avoiding awkward boundaries and long-prefix
sequences — is a throughput win the dependency scheduler alone cannot deliver.

## Design prerequisites

- Per-target decoder rules (how many, which slots accept complex instructions,
  length limits) in [O0174](O0174-target-cost-models.md).
- The scheduler must be able to express a **placement** preference, not only a
  dependency order — the same expressive gap [O0109](O0109-macro-fusion-placement.md)
  runs into.
- Irrelevant on 8086 through 486: there is one decode path, and the constraint
  there is instruction *bytes*, not instruction *shape*.

## Requirements (O0245)

- **Must:** apply a decode placement preference only to the existing optimized
  SPEED assembler scheduler on Pentium and P6 targets. Keep the existing
  schedule exactly on earlier CPUs, SIZE, balanced and disabled optimization.
- **Must:** preserve the existing dependency graph, label/fixup boundaries,
  instruction bytes and window length; never introduce new instructions.
- **Must:** use the target model's width (Pentium: two; P6: three) and distinguish
  secondary-slot candidates, primary-only candidates and unclassified/solo
  encodings. For Pentium require independent pairs; for P6 model the 4-1-1
  template. Treat prefixed, long and unclassified encodings as solo rather than
  guessing their micro-op counts.
- **Should:** choose a ready primary-only instruction at the start of a group,
  then fill remaining slots with eligible ready instructions. Break equal
  preferences using the existing memory-first/stable policy. Retain the
  existing schedule unless the alternative strictly reduces estimated groups.
- **Could:** refine the opcode table when validated with additional timing data.
- **Won't:** simulate actual fetch alignment, AGI, execution ports, prefix
  penalties or exact cycle counts; this is a conservative placement heuristic.

### Observable behavior

- Given independent stores and register moves, when scheduling for a superscalar
  SPEED target, then fill secondary slots with register moves rather than
  clustering all stores, if this reduces estimated decode groups.
- Given the same stream on an earlier target or with a non-SPEED cost objective,
  when scheduling, then retain the original memory-first schedule.
- Given register, flag or memory dependencies, or labels/fixups/unrecorded
  instructions, when scheduling, then retain the existing legality constraints.
- Given unknown or prefixed encodings, when estimating decode groups, then do
  not assign them to secondary slots.

### References

Independent implementation from Intel's
[Pentium Processor Family Developer's Manual, volume 1, instruction pairing rules](https://kib.kiev.ua/x86docs/Intel/Pentium/241428-004.pdf)
and [Intel Architecture Optimization Reference Manual, chapters 1–2, decoder scheduling](https://www.cs.cmu.edu/afs/cs/academic/class/15213-f01/docs/intel-opt.pdf).
These describe hardware behavior; no external implementation is imported.
The model is deliberately more restrictive than the hardware, including a
seven-byte maximum and solo treatment for prefixes. Actual throughput is not
measured by the functional oracle.
