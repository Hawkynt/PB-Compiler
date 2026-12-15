# O0233 — Hardware divide for constant divisors

| | |
|---|---|
| **Status** | ✅ Implemented — inline signed LONG divide/remainder on optimized 386+ |
| **Stage** | x86 back end (instruction selection) + runtime |
| **Source** | `Backend/InstructionSelector.cs` — `SelectWideDivide`, `SelectNativeWideDivide`; `Backend/MachineEmitter.cs` — `Cdq`; `Runtime/DosRuntime.Math.cs` — fallback `EmitLongDivide` |
| **Gate** | `--optimize` + `$CPU 80386`, constant divisor with \|d\| ≥ 2 |
| **Verified by** | `O0233HardwareConstantDivideTests`, `BackendCpuTargetTests.LongDivide_GivenA386Target_ThenQuotientsAndRemaindersTruncateTowardZero`, `tests/diff/DIFF71.BAS` |
| **Split from** | [C0001](C0001-386-codegen.md) |

## What it is

A `LONG` divide or modulo by a compile-time-constant divisor of magnitude ≥ 2
uses the hardware `IDIV`/`DIV` instead of the `rt_ldiv`/`rt_lmod` runtime
routines. The hardware truncates toward zero and takes the dividend's sign for
the remainder — which is exactly PB's `\` and `MOD`.

The IR selector stages the dividend through a private dword frame cell, uses
`CDQ` and `IDIV ECX`, and copies the full result back to the word-pair ABI.
AX, DX and CX aliases are pinned for scheduling and allocation. The runtime
continues to handle variable divisors, excluded constants and baseline CPUs.
Existing strength reductions can eliminate division before selection.

## Sample

```basic
$CPU 80386
DIM n&, q&
q& = n& \ 10
```

## Without / with

```asm
    mov     ax, [n]          ; without: a runtime long-division routine
    mov     dx, [n+2]
    mov     bx, 000Ah
    xor     cx, cx
    call    rt_ldiv

    mov     eax, [n]         ; with
    cdq
    mov     ecx, 0000000Ah
    idiv    ecx
```

## Why it is safe

The `|d| >= 2` gate rules out both hardware traps: divide-by-zero and the
`MININT \ -1` overflow. So the runtime path is dropped **only** where it could
not have trapped, and the Error-11 guard is unnecessary by construction.
Variable divisors, constants -1, 0 and 1, non-optimized code and pre-386 targets
keep `rt_ldiv`/`rt_lmod` when the divide remains in IR.

## Requirements and acceptance

- **Must:** Given optimized x86-16 code targeting 386 or later and a remaining
  signed i32 divide or remainder by a constant in the signed LONG range
  excluding -1, 0 and 1, when selecting instructions, emit CDQ and dword IDIV
  without a long-division runtime call. Take the quotient from EAX or remainder
  from EDX and preserve the complete 32-bit result in the existing word-pair ABI.
- **Must:** Given a variable divisor, an excluded constant, an older processor
  or optimization disabled, retain the runtime path and its error/wrap semantics.
- **Must:** Preserve values live across division, including overlapping 16-bit
  register aliases. Test selection, scheduling, allocation and execution with
  both signs of operands and LONG extrema.
- **Should:** Retain existing strength reductions that eliminate the division
  before instruction selection.
- **Won't:** Change unsigned DWORD division, QUAD division, runtime ABI or
  other targets as part of this pass.

Instruction semantics: Intel 80386 Programmer's Reference Manual,
[section 3.2](https://pdos.csail.mit.edu/6.828/2004/readings/i386/s03_02.htm).
The implementation uses the existing assembler and selector conventions;
no external implementation code is imported.
