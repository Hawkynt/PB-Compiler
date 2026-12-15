# O0058 — 386/486 register allocation (the multi-register tier)

| | |
|---|---|
| **Status** | ⬜ Planned |
| **Stage** | Emitter, on the SSA liveness |
| **Related** | [O0005](O0005-register-residency.md) (the complete 8086 tier), [C0001](C0001-386-codegen.md), [O0072](O0072-register-reassignment.md) |
| **Split into** | [O0243](O0243-byte-register-packing.md) |

## The idea

On the 8086 only SI and DI are callee-stable, and
[O0005](O0005-register-residency.md) has taken that tier as far as it goes. On a
386 the picture changes: six 32-bit GP registers (EAX–EDX, ESI, EDI) exist, and
EBX/ESI/EDI survive the internal ABI, so **several hot LONG/INTEGER locals can
live in registers at once** across a region.

Two sub-items:

- **Multi-register allocation over the SSA live ranges**, paired with C1's
  `DX:AX → EAX` representation change (without it, a LONG in EAX costs four
  scratch moves and is slower than the ADD/ADC pair).
- **8-bit sub-register packing**: two non-escaping `BYTE` locals share one
  16-bit register's halves (`DL`/`DH`, `BL`/`BH`). Sound only when the allocator
  proves neither half is clobbered by an op that writes the whole 16-bit
  register — `MUL`/`DIV`/string ops touch AX, address math touches BX/SI/DI — so
  AX's halves are poor candidates while BX/DX halves work for byte-heavy code.
  Best done *inside* the allocator, which already tracks per-register liveness,
  rather than as a separate pass.

## Applies to

```basic
$CPU 80386
$OPTIMIZE SPEED
DIM i&, sum&, prod&, a&(0 TO 999)
FOR i& = 0 TO 999
  sum& = sum& + a&(i&)
  prod& = prod& XOR a&(i&)
NEXT
```

## Today

`sum&` and `prod&` are 4-byte stack cells; each update is a load pair, an
ADD/ADC or XOR pair, and a store pair.

## Planned

```asm
    xor     esi, esi         ; sum&
    xor     edi, edi         ; prod&
    ...
Top:
    mov     eax, [ebx]
    add     esi, eax
    xor     edi, eax
    ...
```

## What it needs

The hard parts are the ones every real allocator has: **spilling**, the **call
ABI** (calls clobber AX/BX/CX/DX), **`ON ERROR` re-entry** (a handler must see
memory, not registers), and **string/FLEX locals** whose handles the epilogue
must free. Gate conservatively, exactly as the 8086 tier does.

## Requirements and acceptance (issue #429)

- **Must:** Under optimized 386/486 SPEED selection, independent LONG/DWORD
  loop recurrences may share the existing six physical allocation slots with
  INTEGER values. A native dword and its word/byte aliases must never overlap
  another allocated value.
- **Must:** A recurrence fed by a LONG element loaded from a compiler-owned
  near array (stack or static/module storage) can keep its arithmetic whole.
  The element is captured at the original load, not reread at a later use.
  Unknown pointers, far/device reads and runtime pair results remain on the
  conservative path.
- **Must:** Baseline, optimization-off and non-SPEED selection retain word
  pairs. Pair-only ABI consumers and phi edges preserve both halves; any
  conversion on a phi edge executes in its predecessor before the copies.
- **Must:** On optimized 386/486 SPEED, when the four byte-addressable
  slots are exhausted, two exclusively byte-width live ranges may occupy
  DL/DH or BL/BH. A mixed word/byte view, a dword, an argument loaded by
  the word-sized prologue or a physical-register reservation may not share
  a slot. The ordinary pool remains the first choice.
- **Should:** Prefer register residency over spills where the live set fits;
  reuse the existing clobber, spill and coalescing machinery.
- **Could:** Extend native leaves to other independently proven RAM reads.
- **Won't:** Change the calling convention, widen arbitrary device accesses,
  or introduce a second allocator. Packing on older CPUs and later CPUs
  with different partial-register costs is outside this tier.

### Observable behavior

- Given two loop-carried LONG accumulators fed by one near array element,
  when selected for 386/486 SPEED, then the element is loaded once at dword
  width and both updates are dword operations (no ADD/ADC pair).
- Given the same recurrence outside the gate, then its loads and updates
  remain word pairs.
- Given a native value entering a word-pair phi, when the edge is lowered,
  then its bridge and both copies occur before the predecessor terminator.
- Given an unknown or device address, then no new native load is introduced.
- Given six simultaneously live byte-only locals, when allocating for 386/486
  SPEED, then the four ordinary byte slots and DH/BH can hold all six without
  spills. Given a word/dword occupying a parent slot or a pinned write in a
  live range, then its high byte is unavailable. Outside the CPU/objective gate,
  no high-byte packing is introduced.

Architecture reference: Intel 80386 Programmer's Reference Manual (1986),
[section 2.5](https://casys-kaist.github.io/jos/ref/i386/s02_05.htm)
and section 14.2 (real-address mode operand-size override). The existing
linear scan, liveness and ABI are reused; no external implementation is
incorporated.
