# O0015 — UDT zero-cost copy and compare

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR lowering + IR middle end + runtime |
| **Source** | `Ir/IrLowering.cs` (whole-record assignment as `llvm.memcpy`); `Ir/Passes/MemoryRoutineSpecialization.cs` — `TryMemcpy`; `Ir/Passes/AggregateBlockScalarization.cs`; `Runtime/DosRuntime.Memory.cs` — `rt_memcpy`; `Runtime/DosRuntime.Core.cs` — `EmitRepMovsbWidened` |
| **Gate** | `--optimize`; DWORD-wide moves additionally need `$CPU 80386` |
| **Verified by** | `tests/diff/DIFF23.BAS` (odd/even TYPE sizes, copy + compare), `DIFF34.BAS` (self-copy/compare); `PowerBasic.Compiler.Tests/Runtime/UdtBlockCopyTests.cs` (opcode gates and exact bytes/guards/registers) |
| **Related** | [C0001](C0001-386-codegen.md), [R0003](R0003-string-engine.md), [O0059](O0059-scalar-replacement.md) |
| **Split into** | [O0214](O0214-udt-compare-widening.md), [O0215](O0215-udt-self-copy-elision.md), [O0216](O0216-udt-self-compare-fold.md), [O0242](O0242-movsd-block-copy.md) |

## What it is

**This page covers the whole-`TYPE` block copy.** IR lowering spells a
whole-UDT assignment as an `llvm.memcpy` of the record's size. When optimizing,
`MemoryRoutineSpecialization` expands a constant-size copy into paired
load/store scalars — words on an 8086/286, dwords on a 386+, a byte for an odd
tail — as long as it needs no more stores than the target's budget
(`TargetCost.MaxStoresPerMemcpy`: 3 on an 8086, 4 on a 286/386, more on later
cores). A larger copy calls `rt_memcpy`, which is `REP MOVSB` without optimization, `REP MOVSW` plus a byte tail on
an optimized 8086/286, and `REP MOVSD` plus a byte tail on an optimized 386+
target (after any legal vector prefix).
`AggregateBlockScalarization` goes further where the record's field accesses
prove a complete byte partition, splitting the copy into those fields.

The listing below illustrates the effect of widening; actual small constant
copies may be specialized into scalar moves instead.

Field access was already zero-cost: a direct constant-offset memory access.

The compare widening, the self-copy elision, the self-compare fold and the
DWORD-wide form each have their own entry (see *Split into* above).

## Requirements (O0015)

- **Must:** Given a non-overlapping whole-record copy that reaches the DOS
  runtime, when optimization is enabled on an 8086/286 target, then copy
  `CX / 2` complete words with `REP MOVSW`, followed by `CX mod 2` bytes.
  Zero-length copies must not access either buffer; odd offsets are legal.
- **Must:** Given the same copy without optimization, then retain `REP MOVSB`.
  On optimized 386+ targets retain the existing vector/DWORD path and byte tail.
- **Must:** Preserve the source, bytes outside the destination, the final
  SI/DI offsets, exhausted CX, restored DS/ES and the forward-copy convention.
- **Should:** Reuse the existing target-aware copy emitter without changing
  other callers' pre-386 behavior (in particular, string copies).
- **Could:** Refine the cost threshold for small block copies separately.
- **Won't:** Implement the independently tracked compare and identity passes
  or change the IR scalarization budget here.

The instruction semantics are from the [Intel MOVS instruction reference](https://intel.github.io/SDM/instruction/MOVS-MOVSB-MOVSW-MOVSD-MOVSQ.html).
No external implementation code is required.

## Sample

```basic
TYPE Point
  data AS STRING * 17
END TYPE

DIM a AS Point, b AS Point
b = a
PRINT b.data
```

## Without the optimizer (copy kernel, segment setup omitted)

```asm
    lea     si, [a]
    lea     di, [b]
    mov     cx, 0011h        ; 17 bytes
    rep     movsb            ; byte at a time
```

## With the optimizer (8086 copy kernel, segment setup omitted)

```asm
    lea     si, [a]
    lea     di, [b]
    mov     cx, 0011h
    push    cx
    shr     cx, 1
    rep     movsw            ; 8 words on 8086/286
    pop     cx
    and     cx, 1
    rep     movsb            ; 1 remaining byte
```

## Equivalent BASIC

```basic
b.data = a.data
PRINT b.data
```

## Why it is safe

- Widening a block move changes only the transfer width, never the bytes moved;
  odd tails are handled explicitly.
- `llvm.memcpy` promises non-overlapping operands, so each scalar load can be
  paired directly with its store. Far pointers, volatile copies and
  non-constant sizes keep the call.
- `AggregateBlockScalarization` splits a copy only when the regions cover the
  whole record without gaps or overlap; padding, UNION type-punning, dynamic
  offsets and escapes keep the byte operation.

## Limits

Scalar replacement (decomposing a non-escaping UDT into independent, register
allocatable field variables) and field-wise compare with early-out are
[O0059](O0059-scalar-replacement.md), which needs the register allocator.
