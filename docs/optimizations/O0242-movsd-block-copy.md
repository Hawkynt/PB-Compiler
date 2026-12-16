# O0242 — DWORD block copy for TYPE and `LSET`

| | |
|---|---|
| **Status** | 🟡 Partial — whole-`TYPE` runtime copies are word-wide on optimized 8086/286 and DWORD-wide on optimized 386+; other copy paths are tracked separately |
| **Stage** | IR middle end + runtime |
| **Source** | `Ir/IrLowering.cs` (record copies as `llvm.memcpy`); `Ir/Passes/MemoryRoutineSpecialization.cs` (small constant sizes inline); `Runtime/DosRuntime.Memory.cs` — `rt_memcpy`; `Runtime/DosRuntime.Core.cs` — `EmitRepMovsbWidened` |
| **Gate** | `--optimize` (word-wide, 8086-safe) + `$CPU 80386` (dword-wide) |
| **Verified by** | `tests/diff/DIFF23.BAS` |
| **Split from** | [R0003](R0003-string-engine.md) / [O0015](O0015-udt-zero-cost.md) |

## What it is

Whole-`TYPE` copies, `LSET` and BCD block moves run **word-wide** (`REP MOVSW`,
8086-safe) under the optimizer and **DWORD-wide** (`REP MOVSD`) under
`$CPU 80386`, with odd tails byte-copied.

On the IR path a whole-record assignment lowers to `llvm.memcpy`.
`MemoryRoutineSpecialization` expands a small constant-size copy into scalar
loads and stores at the target's width; anything larger becomes a call to
`rt_memcpy`, whose `EmitRepMovsbWidened` body runs `REP MOVSD` plus a `REP MOVSB`
tail when the optimizer is on and the target has 32-bit registers, `REP MOVSW` plus a byte tail on optimized 8086/286 targets, and plain
`REP MOVSB` without optimization. This word-wide path is enabled for
`rt_memcpy`; other copy callers retain their existing behavior.

## Sample

```basic
$CPU 80386
TYPE Buffer
  data AS STRING * 256
END TYPE
DIM a AS Buffer, b AS Buffer
b = a
```

## Without / with

```asm
    mov     cx, 0100h        ; without: 256 byte moves
    rep     movsb

    mov     ecx, 00000040h   ; with: 64 dword moves
    rep     movsd
```

## Why it is safe

Same bytes, wider unit, explicit tail. The source and destination of a whole-UDT
assignment are distinct storage (self-copy elision is separately tracked by
[O0215](O0215-udt-self-copy-elision.md)), so `REP MOVSD`'s forward order is
never observable.
