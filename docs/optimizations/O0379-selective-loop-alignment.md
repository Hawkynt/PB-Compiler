# O0379 — Selective loop alignment

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | `Backend/InstructionSelector.cs`, `Backend/MachineEmitter.cs`, `Backend/MachineLoopRotation.cs`, `Backend/MachineBranchCleanup.cs`, `Backend/MachineIr.cs`, `Ir/Analysis/IrScalarEvolution.cs` |
| **Verified by** | `SelectiveLoopAlignmentTests`, `LoopAlignmentTests`, `MachineLoopRotationTests`, `IrScalarEvolutionTests`, `BackendDialectDifferentialTests` |
| **Stage** | x86-16 back end (emission) |
| **Related** | [O0231](O0231-loop-top-alignment.md), [O0268](O0268-profile-collection.md), [O0374](O0374-hot-page-packing.md) |

## Requirements

- **Must:** under the existing O0231 optimizer, SPEED and 486+ gate, omit
  the 16-byte loop-top pad for a natural loop whose canonical header test
  proves fewer than eight body iterations. Preserve the existing alignment
  for eight or more iterations and for unknown counts.
- **Must:** use the shared fixed-width scalar-evolution analysis, not a
  source-text or machine-immediate heuristic. Carry the cold-loop decision
  through instruction selection, machine loop rotation and allocation clones.
- **Must:** preserve control flow and output in every dialect and optimization
  mode. Padding still precedes the target label; back edges skip it.
- **Should:** preserve alignment for unclassified cyclic machine targets,
  including loops whose bounds are not provable. Opaque inline assembly
  retains the conservative backward-edge policy.
- **Must:** do not pad a backward layout edge that does not close a cycle;
  loop rotation and branch placement can put an exit before its predecessor.
- **Could:** refine the threshold with measured hardware performance.
- **Won't:** introduce runtime profile collection or change loop structure,
  the alignment boundary, or the target cost gate in this pass.

Eight is a static profitability cutoff, not a hardware guarantee: very short
loops are unlikely to amortize up to fifteen padding bytes. Missing evidence
retains O0231 rather than risking a regression on a genuinely hot dynamic loop.
Nested loops are judged individually by their own trip count, not the outer
loop's count. If multiple loop entries share a machine target, preserve the
pad if any of them remains eligible. Scalar evolution stops at the cutoff
instead of simulating the full trip count of a long or wrapping loop.

## Applies to

```basic
FOR i% = 0 TO 2 : PRINT i% : NEXT      ' three trips: do not pad
FOR i& = 0 TO 99999 : PRINT i& : NEXT  ' long loop: alignment eligible
```

## Observable behavior

- Given a surviving canonical loop with 0–7 trips, when selected and emitted
  under 486+ SPEED, then its machine loop target requests no padding.
- Given a loop with 8 or more trips or an unknown count, when emitted under
  that gate, then existing alignment remains eligible.
- Given a short loop fully unrolled by the middle end, when emitting the
  program, then no loop padding is recorded. Procedure-entry padding is
  measured separately and its policy is unchanged.
- Given a source-empty short delay loop preserved by the middle end, when
  emitted under 486+ SPEED, then its surviving loop remains unpadded.
- Given a cold loop whose guard is rotated to the latch, when emitting the
  new backward target, then it remains unpadded.
- Given a non-SPEED, pre-486 or unoptimized compilation, then O0231's gate
  remains unchanged.
- Given the same BASIC program, when run in both optimizer modes, then
  output and exit status agree.

## Reference

The [GCC optimization options manual](https://gcc.gnu.org/onlinedocs/gcc/Optimize-Options.html)
describes the same trade-off for `-falign-loops`: repeated execution can
amortize padding, while cold loops are excluded. This is an independent
repository-specific policy based on that documented behavior; no external
implementation code is used.
