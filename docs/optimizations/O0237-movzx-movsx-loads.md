# O0237 — `MOVZX`/`MOVSX` byte loads

| | |
|---|---|
| **Status** | ✅ Implemented on the IR path |
| **Stage** | x86 back end (instruction selection) |
| **Source** | `Backend/InstructionSelector.cs` (`SelectExtendingByteLoad`, `TryEmitByteExtension`; O0091 also selects direct extensions for Pentium/P6 SPEED), `Backend/MachineIr.cs`, `Backend/MachineEmitter.cs` |
| **Gate** | `--optimize` + `$CPU 80386` |
| **Tests** | `Backend/O0237ByteLoadTests.cs` |
| **Split from** | [C0001](C0001-386-codegen.md) |

## What it is

A `BYTE`/`SBYTE` cell read widens in **one** instruction instead of a load plus
a separate extension.

The x86-16 selector folds a single-use byte load and its same-block integer widening at
the original load position. A word result uses a single extending memory read;
a LONG result uses the same extending read for its low word, retaining the
word-pair ABI. Immediate values, shared byte loads and earlier CPU targets
retain the existing selection.

Byte widening whose source is a register or a spill cell (O0089) uses
MOVZX/MOVSX only where O0091's cost decision prefers it, on Pentium-or-later
SPEED targets. Other targets keep the AL staging sequence.

## Sample

```basic
$CPU 80386
DIM b AS BYTE, s AS SBYTE, n%, m%
n% = b
m% = s
```

## Without / with

```asm
   mov     al, [b]          ; without
   xor     ah, ah
   mov     al, [s]
   cbw

   movzx   ax, byte ptr [b] ; with
   movsx   ax, byte ptr [s]
```

## Why it is safe

The memory access remains byte-sized and at the original SSA load position,
so stores between the read and the cast cannot change its value. Both instructions
write the full destination word and leave flags unchanged (unlike XOR AH,AH).
Inline-assembly functions retain the baseline selection to avoid changing visible
machine flags or register staging.

## Acceptance criteria

- **Must:** Given an optimized 386-or-later target, when a single-use byte load
 is widened to a word, then selection emits `MOVZX` or `MOVSX` from memory,
 according to the cast, with one byte read and no flag writes.
- **Must:** Given an earlier CPU or disabled optimization, then neither new
 opcode is selected. Given a shared load, its original value remains available.
- **Must:** Given byte boundary values, both optimizer modes produce identical
 output; signed and unsigned results agree with the specified extension.
- **Should:** Preserve the LONG word-pair representation and extend its low word
 directly from memory when eligible.
- **Could:** Fuse additional multi-use patterns in a later optimization.
- **Won't:** Change the calling convention or non-x86 targets.

Reference: Intel 80386 Programmer's Reference Manual, chapter 17,
[MOVZX](https://pdos.csail.mit.edu/6.828/2007/readings/i386/MOVZX.htm) and
[MOVSX](https://www.ardent-tool.com/CPU/docs/Intel/386/manuals/prref386/MOVSX.htm).
The implementation uses the existing assembler; no external code is copied.

## See also

An extension whose result is already guaranteed correct should not be emitted at
all — [O0089](O0089-extension-elimination.md).
