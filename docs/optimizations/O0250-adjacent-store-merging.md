# O0250 — Adjacent store merging

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | `Ir/Passes/PrivateByteStorePacking.cs`; `Backend/InstructionSelector.AdjacentStores.cs`, `CollectPackedStore`, `SelectPackedStore` |
| **Gate** | native `--optimize`; 32-bit packets require `$CPU 80386` or later |
| **Verified by** | `PrivateByteStorePackingTests`: constant and computed packets, barriers, object bounds, device exclusion and executed record fields |
| **Stage** | Emitter |
| **Related** | [O0136](O0136-adjacent-access-merging.md), [O0033](O0033-constant-store.md), [C0001](C0001-386-codegen.md) |
| **Split from** | [O0136](O0136-adjacent-access-merging.md) |

## The idea

Consecutive stores to adjacent cells combine into one wider store. With constant
values the merged immediate is folded at compile time; with computed values the
parts are assembled in a register first.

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

```asm
    mov     dword ptr [p], 04030201h    ; one store instead of four
```

## What it needs

- Adjacency, alignment and **little-endian** ordering of the merged constant.
- No barrier in between that could observe the partial state — and hardware
  registers reached through `DIM … AT` or `POKE` must be excluded outright,
  since a device may care about the individual writes.
- Under `$ERROR` modes, the individual stores' trap behavior must be preserved.

## Requirements and acceptance

- **Must:** reuse the late native private-store packing pass. Combine complete,
  same-width 8-bit or 16-bit cells within one proven non-escaping near stack
  object, in little-endian address order. Use word stores on the 8086 and
  dword stores only when the target has 386 scalar memory operations.
- **Must:** fold constant packets; for already evaluated integer operands,
  assemble their raw bits in a register before a single wider store. Never
  speculate a computation or move a store across a possible observation or
  trap. Preserve the optimizer-off path.
- **Must:** reject gaps, overlaps, out-of-bounds cells, unknown provenance,
  escaped objects and device accesses. Inline assembly is an opaque barrier.
- **Should:** prefer the widest complete packet; accept unaligned ordinary
  RAM stores on x86 (the existing private byte packer already does this).
  Alignment affects cost, not correctness, on these real-mode targets.
- **Could:** extend the provenance proof to additional storage classes.
- **Won't:** merge arbitrary globals, BYREF, far pointers, DIM AT, POKE,
  floating-point stores, or stores across control-flow boundaries.

Given adjacent private integer cells, when native optimization is enabled,
then the selected store contains their original bit patterns in increasing
address order. Given a narrower CPU, an intervening observation, an incomplete
packet, an escaped address or a potentially trapping computation, when packing
runs, then unsupported stores remain independent.

### References

Intel 80386 Programmer's Reference Manual, sections
[3.1](https://www.ardent-tool.com/CPU/docs/Intel/386/manuals/prref386/s03_01.htm)
and [16.2](https://pdos.lcs.mit.edu/6.828/2016/readings/i386/s16_02.htm):
byte, word and dword MOV and operand-size overrides. Implementation extends
the repository's LGPL-3.0-or-later packing pass; no external code is reused.
