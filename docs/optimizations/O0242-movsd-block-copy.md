# O0242 — DWORD block copy for TYPE and `LSET`

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR middle end + runtime |
| **Source** | `Ir/IrLowering.cs` (record copies as `llvm.memcpy`); `Ir/Passes/MemoryRoutineSpecialization.cs` (small constant sizes inline); `Runtime/DosRuntime.Memory.cs` — `rt_memcpy`; `Runtime/DosRuntime.Core.cs` — `EmitRepMovsbWidened`; `Runtime/DosRuntime.Strings.cs` — `EmitStoreFixed`; `Runtime/DosRuntime.Strings2.cs` — `EmitJustify` |
| **Gate** | `--optimize` (word-wide, 8086-safe) + `$CPU 80386` (dword-wide) |
| **Verified by** | `O0242BlockCopyTests`, `BackendRuntimeCallTests`, `BackendFieldTests`; `tests/diff/DIFF23.BAS`, `DIFF14.BAS`, `DIFF20.BAS` |
| **Split from** | [R0003](R0003-string-engine.md) / [O0015](O0015-udt-zero-cost.md) |

## What it is

Whole-`TYPE` copies, `LSET` and BCD block moves run **word-wide** (`REP MOVSW`,
8086-safe) under the optimizer and **DWORD-wide** (`REP MOVSD`) under
`$CPU 80386`, with odd tails byte-copied.

On the IR path a whole-record assignment lowers to `llvm.memcpy`.
`MemoryRoutineSpecialization` expands a small constant-size copy into scalar
loads and stores at the target's width; anything larger becomes a call to
`rt_memcpy`. With optimization enabled, `EmitRepMovsbWidened` uses `REP MOVSW`
with at most one byte remaining on pre-386 CPUs or `REP MOVSD` with at most
three bytes remaining on 386+ CPUs, after any existing vector prefix. Without
optimization the kernel stays byte-wide. Fixed-string LSET uses the same copy
emitter after clamping the length and before blank padding. Dynamic LSET/RSET
uses it after establishing the two heap offsets, restoring DS before releasing
the source handle. BCD fields in a record are copied as raw storage; scalar
BCD arithmetic and conversions are unchanged.

## Acceptance criteria (MoSCoW)

- **Must:** Given a forward block copy of N bytes, when optimization is disabled,
  retain byte transfers; when enabled on an 8086/286, transfer N / 2 words and
  N % 2 bytes; on a 386+, transfer N / 4 DWORDs and N % 4 bytes after any
  existing vector prefix.
- **Must:** Given zero, odd, even or unaligned lengths, copy exactly N bytes,
  advance SI and DI by N and leave CX zero without changing the segment ABI.
- **Must:** Preserve TYPE and LSET results, including truncation and blank padding,
  and preserve BCD values in record copies. Compare optimized and faithful
  output and retain the existing vintage-compiler differential coverage.
- **Should:** Reuse the shared copy emitter for fixed and dynamic string
  justification where the source is independent of the destination.
- **Could:** Retain the existing scalar specialization for small records.
- **Won't:** Change record layouts, numeric conversion, dialect semantics,
  or introduce new copy-loop recognition.

Instruction semantics: Intel 80386 Programmer's Reference Manual,
[MOVS](https://courses.cs.washington.edu/courses/cse451/21sp/readings/i386/MOVS.htm);
the operand width does not change the 16-bit address/count registers.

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

    mov     cx, 0080h        ; optimized 8086: 128 word moves
    rep     movsw

    mov     cx, 0040h        ; optimized 386: 64 dword moves
    rep     movsd
```

## Why it is safe

Same bytes, wider unit, explicit tail. The source and destination of a whole-UDT
assignment are distinct storage (self-copy elision is separately tracked by
[O0215](O0215-udt-self-copy-elision.md)), so `REP MOVSD`'s forward order is
never observable.
