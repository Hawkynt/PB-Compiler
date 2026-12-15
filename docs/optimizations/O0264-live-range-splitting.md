# O0264 — Live-range splitting around calls

| | |
|---|---|
| **Status** | ✅ Implemented — call-free register regions, with conservative fallback |
| **Source** | `Backend/Spiller.CallRegions.cs`, `Backend/LinearScanAllocator.cs`, `Backend/InstructionSelector.cs` |
| **Gate** | `--optimize` and 386+ x86-16 |
| **Verified by** | `O0264LiveRangeSplittingTests`, `BackendErrorHandlerTests`, dialect differential suites |
| **Stage** | Register allocation |
| **Related** | [O0176](O0176-register-pressure-scheduling.md), [O0058](O0058-386-register-allocation.md), [O0087](O0087-rematerialization.md) |
| **Split from** | [O0176](O0176-register-pressure-scheduling.md) |

## The idea

A value that is live across a call currently loses its register for its **entire**
lifetime, because the calling convention lets the callee clobber it. Splitting
the range means keeping it in a register before and after the call and spilling
only the crossing part — or rematerializing it afterwards
([O0087](O0087-rematerialization.md)).

## Applies to

```basic
DIM i%, acc%, a%(0 TO 99)
FOR i% = 0 TO 99
  acc% = acc% + a%(i%)
  CALL Report(i%)            ' the call is why acc% cannot stay resident today
NEXT
```

## What it needs

- An allocator with live ranges to split ([O0058](O0058-386-register-allocation.md)).
- The call ABI's clobber set — and on 8086 the observation that **SI/DI are
  callee-owned scratch**, which is precisely why cross-call residency is
  impossible there and why this item belongs to the 386 tier.
- Interaction with `ON ERROR`: a handler re-entering the frame must see memory,
  so a split range has to be flushed at any point a fault can be taken.

## Requirements and acceptance

- **Must:** On optimized 386+ x86-16 allocation, use actual liveness at a
  clobbering near or far call, not merely the interval hull. When allocation
  needs spilling, split eligible values into register-resident regions.
  A region ends at a call or basic-block boundary; all its uses and definitions
  share one virtual register. Save the last definition when the value is live
  out of the region and reload once before the first read of the next region.
  CFG joins and back edges use one private, width-correct frame cell per value.
- **Must:** Preserve existing register constraints, argument staging, flags,
  and memory semantics. Keep the existing allocator and rematerialization
  fallback for unsupported shapes, mixed-width definitions, and allocation
  failures. Do not apply region splitting in a function with non-local error
  handler control flow or inline assembly; its original memory/allocator
  contract is unchanged. No new optimization on 8086/286 or optimizer-off.
- **Should:** Avoid saves of dead values and reloads in regions that define
  before reading. Reuse an immutable argument's existing parameter cell.
- **Could:** Extend independent register residency across CFG edges without
  a frame transfer.
- **Won't:** Change the calling convention or introduce a new allocator.

Given a value updated before a call and read twice afterwards, when optimized
386 allocation encounters the call clobber, then both reads use one fresh
register interval and only one save/reload pair is needed. Given a loop-carried
value, each predecessor that defines it must make its live-out value available
to the successor through the same cell. Given a dead-at-call value, an older
CPU, optimizer-off, or a function with an error handler, the existing
allocation policy is retained.

Reference: [Wimmer and Mössenböck, Optimized Interval Splitting in a Linear Scan
Register Allocator (2005)](https://ssw.jku.at/Research/Papers/Wimmer05/).
The implementation is original and uses the existing MIR and spiller; no
external implementation code or dependency is imported.
