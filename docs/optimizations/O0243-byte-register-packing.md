# O0243 — 8-bit sub-register packing

| | |
|---|---|
| **Status** | 🟡 Partial — DX/BX byte lanes are allocated under optimized 386/486 SPEED; older/later target profitability remains open |
| **Stage** | Register allocation |
| **Source** | `Backend/LinearScanAllocator.cs` — `TryPackedByte`, `PackableByteRegisters` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` + `$CPU 80386`/`80486` |
| **Verified by** | `O0058BytePackingTests` |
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
- **Still open — target-dependent profitability**: this can win on an 8086, where
  registers are scarce and there is no penalty, and a partial-register **stall**
  on a P6-class core ([O0091](O0091-partial-register-hazards.md)). Exactly the
  case the cost model exists for.
