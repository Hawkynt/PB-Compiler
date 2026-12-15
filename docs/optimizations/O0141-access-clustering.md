# O0141 — Memory access clustering

| | |
|---|---|
| **Status** | ✅ Implemented (independent BP-relative accesses in fixup-free windows) |
| **Stage** | Scheduler |
| **Source** | `Asm/Assembler.Schedule.cs` — `RunSchedule` |
| **Gate** | Existing optimized standalone SPEED scheduler |
| **Verified by** | `AssemblerAccessClusteringTests` (exact encodings and `Cpu8086` execution in both scheduler modes); full differential runtime oracle pending |
| **Related** | [O0038](O0038-instruction-scheduling.md), [O0136](O0136-adjacent-access-merging.md), [O0174](O0174-target-cost-models.md) |

## Requirements

- **Must:** within the existing scheduler's fixup-free, label-free windows, order
  independent neighboring frame accesses by increasing signed byte displacement
  from BP. Retain the memory/ALU grouping of O0038 and support two-access windows.
- **Must:** preserve register, flags, stack-pointer, x87 and overlapping-memory
  dependencies. Equal offsets retain their relative order. Never move a byte
  block across a label, fixup or unrecorded instruction.
- **Must:** leave disabled scheduling unchanged; preserve observable program
  output in every dialect with optimization on and off.
- **Should:** preserve the existing order at unknown, indexed, segment-overridden
  or potentially wrapping addresses; do not compare unrelated address bases.
- **Could:** enable later adjacent-access merging; on cached CPUs monotonic
  access order can improve spatial locality.
- **Won't:** merge accesses, alter fixups, infer absolute addresses of labels,
  change the inline-assembly scheduler, or claim a measured cycle improvement.

## Observable behavior

- Given independent frame loads or stores at offsets 0, 4 and 2, when scheduled,
  then the byte blocks occur in offset order 0, 2, 4 without changing their length.
- Given a descending pair of independent accesses, when scheduled, then the
  lower displacement comes first, including negative frame offsets.
- Given a register/flag dependency or overlapping store/read, when scheduled,
  then the dependency retains its original direction.
- Given a label, relocation, unknown memory operand or explicit segment
  override between candidates, when clustering runs, then it cannot swap
  candidates across that boundary.
- Given scheduling disabled, when the image is emitted, then the original
  instruction order remains.

## Design

The scheduler records a memory base, displacement and conservative width.
First construct the existing dependency-preserving memory/ALU schedule.
Within that order, swap adjacent inverted memory instructions only when both
are ordinary BP-relative frame accesses with representable signed displacements
and `Conflicts` reports no dependency. An adjacent swap of independent
instructions preserves a topological ordering; stable insertion ordering
needs neither new alias assumptions nor changes to instruction encodings.
Fixup-bearing global fields remain barriers even when their symbolic base is
known. The same byte-length-neutral heuristic applies on all existing SPEED
targets: on 8086 it exposes potential bus-width merges, and on cached targets
it favors locality. Actual access merging and target-specific cache-line
profitability are separate optimizations.

## References

- [LLVM TargetInstrInfo](https://llvm.org/docs/doxygen/classllvm_1_1TargetInstrInfo.html)
  describes base/offset/width memory clustering in a dependency scheduler.
  This implementation is independently derived from PB-Compiler's existing
  scheduler; no external implementation code is reused.
- Intel 64 and IA-32 Architectures Optimization Reference Manual, volume 1,
  describes spatial locality and regular access patterns.
