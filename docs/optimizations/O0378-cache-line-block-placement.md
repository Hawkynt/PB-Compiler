# O0378 — Cache-line-aware block placement

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | `Asm/Assembler.CacheLinePlacement.cs`, `Backend/MachineEmitter.cs`, `CodeGen/TargetCost.cs` |
| **Verified by** | `CacheLinePlacementTests`, existing `LoopAlignmentTests` and dialect differential suite |
| **Gate** | Optimized standalone x86-16, SPEED, 486+ |
| **Stage** | Layout (standalone x86-16 image) |
| **Related** | [O0231](O0231-loop-top-alignment.md), [O0398](O0398-branch-target-alignment.md), [O0379](O0379-selective-loop-alignment.md) |

## Requirements

- **Must:** with optimization and SPEED enabled on 486 or later, consider routed
  procedure entries, loop headers and CFG branch destinations. Static CFG edges
  are a conservative candidate heuristic, not measured execution counts.
- **Must:** after instruction shrinking and branch relaxation, use the actual
  encoded entry span, not a guessed opcode length. A single machine operation
  may expand into several instructions; treat its span as a conservative entry
  bundle. Skip empty or oversized bundles; disable the pass for images containing opaque inline assembly.
- **Must:** use the target cache-line size (486: 16 bytes; Pentium/P6: 32 bytes).
  DOS only guarantees paragraph-aligned code, so use a 16-byte effective
  boundary when the 32-byte physical phase is unknown.
- **Must:** only add the minimum NOP padding for a straddling entry, before its
  label. Bound the cost to three bytes per entry and 32 per image. Keep the
  existing O0231/O0232 alignment policies independent.
- **Must:** update all image addresses, relative and absolute fixup sites and
  segment relocation sites. Reject a nudge if it would invalidate a short
  branch, split a fixup or a label-relative addend, or exceed the near image.
  Optimization off, SIZE, and pre-486 targets must not use this pass.
- **Should:** preserve byte-identical observable output against the existing
  dialect oracle in both optimizer modes.
- **Could:** use measured heat to refine candidate selection in a later pass.
- **Won't:** claim physical alignment after arbitrary relocatable-unit or
  post-link movement; defer that to linker-aware placement.

## Observable behavior

Given a four-byte entry starting at offset 13 of a 16-byte boundary, when
the budget permits, then exactly three NOPs precede the relocated entry.
Given an entry ending exactly at the boundary, starting on it, or requiring
more padding than the budget, then no bytes are inserted. Given a short
branch that would overflow after a nudge, then the entry is left untouched.
Given a shrinking branch before a candidate, when the final layout is
resolved, then the nudge is computed from its final offset. Given an
absolute reference or relocation after a nudge, then it still denotes the
original instruction or object.

## Reference

Intel application note AP-526, *Optimizations for Intel's 32-Bit Processors*
(document 242816), code and data alignment. Cache-line sizes are architectural
facts; the bounded placement policy is original to this compiler. No external
implementation code is incorporated.
