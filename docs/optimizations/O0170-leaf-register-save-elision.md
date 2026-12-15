# O0170 — Leaf register save/restore elision

| | |
|---|---|
| **Status** | ✅ Implemented — final selected DOS leaf proof |
| **Stage** | Emitter |
| **Related** | [O0070](O0070-leaf-frame-elision.md), [O0005](O0005-register-residency.md), [O0058](O0058-386-register-allocation.md) |
| **Source** | `PowerBasic.Compiler/Backend/MachineEmitter.cs`, `Backend/Targets/X86ProductionEmitter.cs`, `Backend/InstructionSelector.cs`, `Backend/LinearScanAllocator.cs` |
| **Tests** | `Backend/LeafRegisterSaveElisionTests.cs`, `Backend/BackendCorpusDifferentialTests.cs`, `Backend/BackendDialectDifferentialTests.cs` |

## ABI and scope

The production DOS x86-16 ABI already treats AX, BX, CX, DX, SI and DI as
caller-saved (see the selector's call clobbers and the allocator's pool order).
Saving SI or DI in every callee would add traffic rather than remove it; the
ordinary allocator already offers AX/CX/DX/BX first, and SPEED loop residency
can use SI/DI without a callee save. BP is the remaining preserved general
register. O0070 normally establishes whether its persistent frame can disappear.

O0170 adds a late leaf proof for the case where the IR could not establish
O0070 eligibility (for example a surviving alloca) but final selection,
allocation and late rewriting have left no referenced frame bytes. Do not
change any calling convention or the hosted/native export wrappers.

## Requirements

- **Must:** with optimization enabled, a returning leaf with no remaining frame
  bytes, no register-argument spills, and no selected BP/EBP or SP/ESP use can
  omit its persistent BP save and restore even when O0070 was not requested.
- **Must:** inspect the final machine instructions, physical clobbers and
  resolved operands, including address base/index/segment registers. Any
  surviving stack/parameter cell, opaque assembly, call, tail transfer,
  indirect jump, x87 operation (which may lower to a software-runtime call),
  or explicit stack manipulation defeats this additional proof. Ordinary RET
  operands that describe live result registers are not tail transfers; they
  are checked like any other register dependency. Procedures
  with source error-handler or inline-assembly state and module exit paths
  are excluded from the additional proof.
- **Must:** stack arguments that still need loading into registers use the
  existing transient BP staging window; retain the convention's RET cleanup.
  A register argument already delivered in a register needs no BP staging.
- **Should:** preserve the existing ordinary register preference and SPEED
  residency; no new allocation pass is needed.
- **Could:** extend proof to other target ABIs separately.
- **Won't:** introduce a new SI/DI preservation contract or remove BP from
  frames that still require it, or enable this optimization in OPTIMIZE OFF.

## Observable behavior

Given a selected leaf with an unused frame slot and no final frame operands,
when emitted with optimization on, then its body and near RET contain no
persistent BP save/restore. With optimization off the established frame remains.

Given an otherwise identical leaf with a live stack/parameter cell, explicit
frame-register dependency, or opaque/non-leaf control transfer, when the
additional proof is attempted, then the ordinary frame remains.

Given a stack-parameter leaf, when its argument has a register home and no
persistent frame survives, then the prologue may stage it using BP and restore
BP before the body, while RET retains the original stack cleanup.

Given a caller with a sentinel BP and known SP, when it calls the leaf,
then the result, BP and SP are identical with and without optimization.

The differential corpus remains the semantic oracle across dialects and
optimizer modes. The 8086 has no SP-relative ModR/M memory form; see
[Intel's architecture manuals](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html)
and O0070. The implementation uses repository ABI and machine IR contracts,
not third-party implementation code.
