# O0239 — `REP STOSD` array zero-fill

| | |
|---|---|
| **Status** | ✅ Implemented — target-gated DWORD zero-fill for static ERASE and conventional, HUGE and EMS allocations, including BSS |
| **Stage** | Runtime |
| **Source** | `Runtime/DosRuntime.Targeting.cs` — `EmitRepStosbZeroWidened`, called by `Runtime/DosRuntime.Memory.cs` (`rt_memset`) and `Runtime/DosRuntime.Arrays.cs` (`rt_arr_alloc`); `Runtime/DosRuntime.Core.cs` — `EmitRepStoswZeroWidened` for HUGE, EMS and BSS |
| **Gate** | `--optimize` + `$CPU 80386` |
| **Verified by** | `tests/diff/DIFF74.BAS`, `PowerBasic.Compiler.Tests/Runtime/O0239ArrayZeroFillTests.cs` |
| **Split from** | [C0001](C0001-386-codegen.md) |

## What it is

`ERASE` on a static array and the zero-fill of a conventional dynamic array
use the shared byte-count zero-fill helper. Small constant fills may still be
expanded inline by `MemoryRoutineSpecialization`. HUGE, EMS and BSS retain the
existing word-count helper.

## Requirements

- **Must:** Given optimization and a 386-or-later target, when a forward zero-fill
  of N bytes reaches `rt_memset` or `rt_arr_alloc`, then store floor(N/4) DWORDs
  (after any legal vector prefix) and exactly N modulo 4 bytes at the tail.
  A zero count writes nothing. Keep the 16-bit address/count size (ES:DI, CX).
- **Must:** Given a nonzero fill byte, disabled optimization or a pre-386 target,
  retain the bytewise path. Preserve the existing segmented calling conventions,
  allocation limits and return values; do not overwrite neighbouring bytes.
- **Should:** Given a released conventional array block or an expanded REDIM
  PRESERVE, subsequent allocation returns zeroed new storage.
- **Could:** Retain the existing target-specific vector prefix for zero fills.
- **Won't:** Change nonzero fill optimization or zero-fill elision policy.

Reference: [Intel SDM, STOS](https://intel.github.io/SDM/instruction/STOS-STOSB-STOSW-STOSD-STOSQ.html).
Only architectural behaviour is used; no external implementation is imported.

## Sample

```basic
$CPU 80386
DIM big%(0 TO 9999)
ERASE big%()
```

## Without / with

```asm
    mov     cx, 4e20h        ; without: 20 000 byte stores
    xor     al, al
    rep     stosb

    mov     cx, 1388h        ; with: 5 000 dword stores (no address-size override)
    xor     eax, eax
    rep     stosd
```

## Why it is safe

The bytes written are identical — only the transfer width changes — and the byte-count tail
is written bytewise when the size is not a multiple of four.

## See also

Not zeroing at all, when an initializing loop dominates every read, is
[O0068](O0068-array-zero-fill-elision.md).
