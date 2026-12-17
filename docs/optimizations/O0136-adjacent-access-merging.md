# O0136 — Adjacent load and store merging

| | |
|---|---|
| **Status** | ✅ Implemented — private scalar copies and immediate stores |
| **Stage** | Late native IR + x86 machine combine / emitter |
| **Source** | `Ir/Passes/AdjacentAccessMerging.cs`, `Ir/Passes/PrivateByteStorePacking.cs`, `Backend/MachineCombiner.cs` |
| **Gate** | `--optimize`; DWORD accesses require 80386+ |
| **Verified by** | `O0136AdjacentAccessMergingTests`, `PrivateByteStorePackingTests`, `O0339MemoryRoutineSpecializationTests` |
| **Related** | [O0015](O0015-udt-zero-cost.md), [C0001](C0001-386-codegen.md), [O0137](O0137-load-widening.md) |
| **Split into** | [O0250](O0250-adjacent-store-merging.md) |

## The idea

Four adjacent byte loads are one 32-bit load; two adjacent word stores are one
dword store. The 8086 already benefits from byte → word merging (one bus cycle
instead of two for an aligned word), and `$CPU 80386` extends it to dwords.

The block-move paths already do this for whole `TYPE`s and strings
([O0015](O0015-udt-zero-cost.md), [R0003](R0003-string-engine.md)); what is
missing is the **scalar** case, where the adjacency is between independent
statements rather than inside one runtime routine.

## Applies to

```basic
TYPE Rgb
  r AS BYTE
  g AS BYTE
  b AS BYTE
  a AS BYTE
END TYPE
DIM p AS Rgb
p.r = 1 : p.g = 2 : p.b = 3 : p.a = 4
```

## Before merging

```asm
    mov     byte ptr [p], 01h
    mov     byte ptr [p+1], 02h
    mov     byte ptr [p+2], 03h
    mov     byte ptr [p+3], 04h
```

## Merged form

```asm
    mov     word ptr [p], 0201h      ; 8086
    mov     word ptr [p+2], 0403h
    ; or, under $CPU 80386:
    mov     dword ptr [p], 04030201h
```

## What it needs

- **Adjacency and alignment** proofs: the offsets must be contiguous and the
  base suitably aligned (a misaligned word access is legal on x86 but costs an
  extra bus cycle — a cost-model question).
- **Endianness** — the merged constant is little-endian, which is what makes the
  literal above `0201h` and not `0102h`.
- No intervening barrier that could observe the partial state (a call, inline
  asm, an interrupt-visible cell). Volatile-ish storage — hardware registers
  reached through `DIM … AT` or `PEEK`/`POKE` — must be excluded entirely.

## Acceptance contract

- **Must:** with native optimization enabled, merge contiguous scalar
  integer copies between two distinct, non-escaping frame objects. Two byte
  copies become one word copy on all x86 targets; four byte copies or two
  word copies become one dword copy on 386+. The original loads must have
  exactly one use each, namely their corresponding store.
- **Must:** combine adjacent constant word stores into a dword on 386+ in
  little-endian order, even when the words differ. Existing private byte
  store packing handles byte constants.
- **Must:** require exact in-object bounds, constant offsets, ascending
  consecutive lanes, ordinary near memory, and a single basic block.
  Calls, inline assembly, device accesses, unknown pointers, overlapping
  objects, additional uses and intervening effects are barriers.
- **Should:** prefer the widest legal profitable access and leave any tail
  scalar. Require naturally aligned offsets within the object. Absolute
  frame alignment is not represented in IR; the real-mode x86 target
  permits unaligned MOV, so this is a profitability filter, not an absolute
  address alignment claim. No new access may extend outside the object.
- **Could:** extend provenance and profitability proofs to other storage
  classes in future.
- **Won't:** widen volatile/absolute accesses, introduce lane extraction
  for independently consumed loads, or move computation/traps across stores.
  Computed independent stores belong to O0250; loop widening to O0137.

### Observable behavior

Given two private byte buffers, when two consecutive scalar loads feed
their corresponding stores, then the native optimizing pipeline emits one
word transfer, with the same bytes in memory. Given four such lanes on a
386, then it emits one dword transfer; on an 8086 it emits two word
transfers. Given two different adjacent constant words, then the low word
occupies the low half of the merged immediate. Given an escaped pointer,
a gap, a misaligned object-relative offset, an observation between copies,
or a load with another consumer, then the original accesses remain.

The existing 386 machine copy combine is reused for native dword emission.
Reference: [Intel 80386 Programmer's Reference Manual, MOV](https://www.ardent-tool.com/CPU/docs/Intel/386/manuals/prref386/MOV.htm)
and [operand-size prefixes](https://pdos.lcs.mit.edu/6.828/2016/readings/i386/s16_02.htm).
The ISA behavior is used as reference material (rung 3); this is an
independent extension of the repository's existing code, not an external
implementation port.
