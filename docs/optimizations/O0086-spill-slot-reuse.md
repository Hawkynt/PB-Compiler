# O0086 — Spill-slot reuse

| | |
|---|---|
| **Status** | ✅ Implemented on the x86-16 IR path |
| **Stage** | Frame layout |
| **Source** | `Backend/SpillSlotReuse.cs`, `Backend/MachineEmitter.cs` |
| **Tests** | `Backend/O0086SpillSlotReuseTests.cs`, backend differential suite |
| **Related** | [O0003](O0003-common-subexpression-elimination.md), [O0019](O0019-zero-elision.md), [O0065](O0065-dead-frame-store-elimination.md) |

## Specification

Compiler-private spill cells with disjoint live ranges may share a frame cell.
The pass runs after allocation and late load/store rewrites, before frame
displacements are assigned, and only with optimization enabled.

- **Must:** preserve selector-owned storage, incoming parameter cells, closure
  and zero-start cells; preserve operand widths, displacements and effects.
  A full-width MOV into a spill cell kills its old value; partial writes and
  read-modify-write instructions conservatively keep the old value live.
  Any reference interferes with every other cell live at that instruction,
  including a dead store that would otherwise clobber a surviving value.
- **Must:** account for direct branches, fallthrough and loops to a fixed point;
  do not recycle cells live on entry or where an address/opaque control transfer
  makes the proof unavailable. Optimizer-off output is unchanged.
- **Should:** deterministically color compatible same-sized cells, compact the
  spill suffix and leave source-owned frame offsets unchanged.
- **Could:** use finer byte-lane liveness or pack differently sized cells.
- **Won't:** recycle source/selector-owned argument staging or allocas based on
  guessed lifetimes, or change the register allocator's spill decisions.

### Observable behavior

Given two equally sized spill cells whose live ranges are disjoint, when the
optimized frame is laid out, then their accesses use one physical cell and
the frame shrinks. Given overlapping ranges, a back-edge carrying a value,
a partial initialization or a read before a definition, then no live value is
overwritten. Given opaque assembly or address-taken spill storage, or disabled
optimization, then the original layout is retained.

For example, a value stored and consumed around a call and a second value
stored and consumed around a later call need only one word of frame storage.
The shorter frame can also shorten zero fill where required and keep more
accesses within the short BP-relative displacement encoding.

The underlying stack-coloring principle is described by LLVM's
[StackSlotColoring](https://llvm.org/doxygen/StackSlotColoring_8cpp_source.html).
This implementation uses the repository's own machine IR and an independently
written liveness analysis; no external implementation code is incorporated.

## Scope of verification

Machine-level fixtures prove layout and interference; executable tests exercise
the portable BASIC program in every dialect with both optimizer modes. The
existing differential corpus remains the independent oracle gate.
