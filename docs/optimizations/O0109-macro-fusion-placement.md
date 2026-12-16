# O0109 — Macro-fusion-aware placement

| | |
|---|---|
| **Status** | ✅ Implemented (target-gated, dependency-safe placement) |
| **Stage** | Assembler scheduling |
| **Source** | `Asm/Assembler.Schedule.cs` — `FindFusionProducer`, `ScheduleWithLast`; `CodeGen/TargetCost.cs` — `CanMacroFuse` |
| **Verified by** | `MacroFusionPlacementTests`, `TargetCostTests`; differential oracle validation pending |
| **Related** | [O0038](O0038-instruction-scheduling.md), [O0081](O0081-flag-reuse.md), [O0174](O0174-target-cost-models.md) |

## Contract

- **Must:** under optimized SPEED, keep or restore an eligible CMP/TEST immediately before its
  consuming conditional jump when the existing def/use dependencies permit it. Do not move a
  branch or change any instruction length, flags, operands, labels or fixups in this placement step.
- **Must:** preserve ordinary scheduling on older or unspecified CPU floors, SIZE and faithful
  builds. The normalized target features, not the host processor, determine the policy.
- **Must:** reject motion across a conflicting register, memory or flags access, an unrecorded
  instruction, label or fixup. Only the last flag writer before the branch can be a candidate.
- **Should:** use the existing CMP-register-zero to TEST canonicalization before placement; consider
  register/register, register/immediate and register/memory forms, but not memory/immediate.
- **Could:** refine profitability for individual processor families and fetch boundaries.
- **Won't:** introduce a scratch register or additional memory load just to enable fusion.

The numeric 586 and 686 floors alone do not identify a fusion-capable core. SSSE3 is used as
a Core-era tuning proxy; SSE4.2 or AVX selects a later policy. These ISA features are not a
guarantee of hardware fusion on every vendor or stepping. The conservative Core policy admits
CMP with carry/zero conditions and TEST with any ordinary Jcc; the later policy also admits
CMP with signed relational conditions. Memory/immediate is excluded in both policies.
A label at the branch or a fixup in the comparison is a conservative barrier.

## Given / when / then

- Given a modern target and independent instructions around a CMP/TEST, when the final
  stream is scheduled, then the eligible flag writer ends immediately before Jcc.
- Given a compare whose operands are overwritten or whose flags are consumed in between,
  when scheduling runs, then the conflicting order is preserved.
- Given an older target, disabled scheduler, unsupported comparison/condition or a barrier,
  when scheduling runs, then the fusion preference is not applied.
- Given the same BASIC program, when either optimization mode is used, then its observable
  output is unchanged against the dialect oracle.

## References

Intel 64 and IA-32 Architectures Optimization Reference Manual, volume 1, section on
macro-fusion (https://cdrdv2-public.intel.com/814198/248966-Optimization-Reference-Manual-V1-049.pdf).
LLVM's X86 macro-fusion implementation (Apache-2.0 with LLVM exception) is a reference for
the scheduling concept; the implementation here is original, using the existing assembler
dependency model and the vendor's documented operand/condition restrictions. No external
implementation code or dependencies are imported.
