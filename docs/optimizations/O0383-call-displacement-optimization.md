# O0383 — Call displacement optimization

| | |
|---|---|
| **Status** | ✅ Implemented for the single-segment x86-16 layout |
| **Stage** | Layout |
| **Source** | `Asm/Assembler.Instructions.cs` (Call), `Emit/Linker.cs` (ImportCall) |
| **Tests** | `Emit/CallDisplacementTests.cs`, `CodeGen/LinkOracleTests.cs` |
| **Related** | [O0361](O0361-weighted-call-graph-clustering.md), [O0386](O0386-caller-callee-colocation.md), [O0384](O0384-branch-island-minimization.md) |

## Contract

The current DOS image places callers and callees in one combined 64 KiB
segment. A direct near call is always `E8 rel16` (three bytes); no rel8
CALL exists. Its displacement is the target offset minus the offset
immediately after the operand, modulo 65536. Distances beyond the signed
16-bit range are therefore representable within this segment in either
direction. A far call is five bytes and also pushes CS, so substituting
one for the other without proving the return convention is unsound.

Reference: Intel 80386 Programmer's Reference Manual, CALL instruction
(https://pdos.csail.mit.edu/6.S081/2018/readings/i386/CALL.htm).
Instruction encodings and IP arithmetic are architectural facts; no
external implementation code is reused.

## Requirements (MoSCoW)

- **Must:** preserve the existing three-byte direct near call for every
  same-segment target, including after final unit layout and across the
  signed displacement boundary, regardless of optimizer settings.
- **Must:** reject an oversized physical linked image before applying
  16-bit relocations; exactly 65536 bytes remains valid.
- **Should:** preserve explicit foreign far references and existing
  unit order, alignment and symbol resolution.
- **Could:** use call weights to choose segment placement once distinct
  code segments are supported.
- **Won't:** introduce multi-segment images, change the call/return ABI,
  or reorder callers merely to reduce a fixed-width displacement.

## Observable behavior

- Given a direct call with a nearby or distant target in the same segment,
  when assembled or linked, then the three-byte encoding reaches that
  target with 16-bit IP arithmetic and requires no segment relocation.
- Given a final combined code/data image larger than 65536 bytes, when
  linking, then a link diagnostic is returned instead of silently
  wrapping a target or relocation.
- Given a supported source program, when run with either optimizer mode,
  its observable output remains identical to the existing oracle.

All native direct calls already have the minimum encoding size in this
layout, so weighted clustering cannot save any call bytes today. Genuine
multi-segment placement remains dependent on the memory-model work in
`docs/ROADMAP.md`; limited-range targets and branch islands remain O0384.
