# O0243 — 8-bit sub-register packing

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | [`LinearScanAllocator.cs`](../../PowerBasic.Compiler/Backend/LinearScanAllocator.cs) |
| **Tests** | [`O0243ByteRegisterPackingTests`](../../PowerBasic.Compiler.Tests/Backend/O0243ByteRegisterPackingTests.cs), [`O0058BytePackingTests`](../../PowerBasic.Compiler.Tests/Backend/O0058BytePackingTests.cs), [`O0243.BAS`](../../tests/diff/O0243.BAS) |
| **Stage** | Register allocation |
| **Gate** | `--optimize`; target cost `SubRegisterPackingProfitable` (every tier before the P6) |
| **Related** | [O0058](O0058-386-register-allocation.md), [O0091](O0091-partial-register-hazards.md), [O0174](O0174-target-cost-models.md) |
| **Split from** | [O0058](O0058-386-register-allocation.md) |

## The idea

Two non-escaping `BYTE` locals share one 16-bit register's halves — `DL`/`DH`,
`BL`/`BH` — doubling the effective register count for byte-heavy code on a
machine that has almost none.

## Applies to

```basic
$OPTIMIZE SPEED
SUB Blit
  LOCAL fg AS BYTE, bg AS BYTE, i%
  FOR i% = 0 TO 999
    ...                      ' both bytes live across the loop
  NEXT
END SUB
```

## Safety and remaining target work

- The allocator must prove **neither half is clobbered** by an operation that
  writes the whole 16-bit register: `MUL`/`DIV` and the string operations touch
  AX, address arithmetic touches BX/SI/DI. So AX's halves are poor candidates
  while BX and DX halves work.
- The allocator offers DH/BH only when the ordinary pool is exhausted and
  the other lane contains an exclusively byte-width value. A whole-register
  reservation excludes both; a parent slot is released only after both expire.
- **Target-dependent profitability**: this is a clear win on an 8086, where
  registers are scarce and there is no penalty, and a partial-register **stall**
  on a P6-class core ([O0091](O0091-partial-register-hazards.md)). The target
  cost model decides; functions with opaque control flow never pack.

## Allocation contract (O0243)

**Must:** In optimized x86-16 allocation, if the normal register pool cannot
hold an overlapping byte-only live interval, offer DH/BH when the matching
low lane holds another byte-only interval. Use the existing
`TargetCost.SubRegisterPackingProfitable` decision; do not pack on P6 or
with optimization disabled. Reserve the containing word until both lanes
expire. Never share with a word/dword value, an address, a mixed-width view,
or a prologue argument (which is loaded as a word). Require an explicit
argument-load plan so the legacy implicit prologue cannot name a high lane.
Retain the existing whole-register clobber, pinned-operand and in-flight reservations; additionally
exclude named physical uses at the endpoints of a packed interval. Do not
pack in functions containing inline assembly.

**Should:** Keep the existing register order and copy preferences when there
is no byte pressure; fall back to the existing spill machinery otherwise.

**Could:** Reuse the now-empty low lane while its high lane remains occupied.

**Won't:** Change the calling convention, promote escaping locals, allocate
AH/CH, or alter the direct emitter.

### Given / When / Then

- Given six overlapping byte-only virtual registers, when allocating for an
  optimized 8086, then all six fit without spilling, including DH and BH.
- Given the same pressure on P6 or with optimization disabled, when allocating,
  then no high lane is assigned.
- Given a mixed-width value, ABI argument or fixed-register clobber, when
  allocating, then a high lane must not overlap the reserved whole register.
- Given two distinct lane values, when executing the emitted instructions,
  then both retain their independent eight-bit values.

Reference: Intel, *8086 Family User's Manual*, October 1979, general
register organization (separately addressable high and low halves).
No external implementation code is reused.
