# O0084 — Cross-statement register caching

| | |
|---|---|
| **Status** | ✅ Done — read-only word-cell runs in the routed x86 emitter |
| **Source** | `Backend/CrossStatementRegisterCache.cs`, `Backend/LinearScanAllocator.cs` (`AdoptWithRegisterCache`) |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Verified by** | `CrossStatementRegisterCachingTests`, `tests/diff/O0084.BAS` |
| **Stage** | Emitter |
| **Related** | [O0005](O0005-register-residency.md), [O0083](O0083-store-to-load-forwarding.md), [O0058](O0058-386-register-allocation.md) |

## The idea

[O0005](O0005-register-residency.md) keeps a value in SI/DI across a **loop**,
where repetition amortizes the load and the flush. The straight-line case was
deliberately excluded — a single use costs one cell access either way — but a
local read *three or four times* across consecutive statements does pay, and
today it is reloaded every time.

## Applies to

```basic
DIM w%, a%, b%, c%
a% = w% + 1
b% = w% * 2
c% = w% - 3
```

## Without caching

```asm
    mov     ax, [w]
    inc     ax
    mov     [a], ax
    mov     ax, [w]          ; reload
    shl     ax, 1
    mov     [b], ax
    mov     ax, [w]          ; reload
    sub     ax, 0003h
    mov     [c], ax
```

## With caching

```asm
    mov     si, [w]          ; one load for the run
    mov     ax, si
    inc     ax
    mov     [a], ax
    mov     ax, si
    shl     ax, 1
    mov     [b], ax
    mov     ax, si
    sub     ax, 0003h
    mov     [c], ax
```

## Profitability and clean regions

- A **profitability rule**: on an 8086 the parked register must save more cell
  accesses than the park costs, which means at least three uses in a barrier-free
  run — and it competes with the loop residency that already owns SI/DI.
- The same clean-region proof [O0005](O0005-register-residency.md) uses (no
  call, no inline asm, no aliasing write), plus ending the cache interval at every
  region exit. Since memory remains authoritative, no store-back is necessary.

## Implementation and limits

The routed x86 emitter tries the cache after ordinary allocation has succeeded.
It works on a copy of the coalesced machine function and adopts it only when a
second sweep succeeds without spilling, each cached word receives SI or DI, and
previously allocated SI/DI loop residents retain their assignments. A direct
word load from a bounded frame slot or named BASIC data cell qualifies; other
memory forms and instructions outside the plain integer whitelist end the proof.
The direct fallback emitter and wide/indirect cells are outside this pass.

## Acceptance contract

- **Must:** with optimization and the speed objective enabled, three or more
  plain word loads of the same direct scalar cell in a single clean machine
  block may share a read-only virtual register. Each original destination
  still receives the value; stores remain write-through.
- **Must:** end a run at a control-flow boundary, call, inline assembly,
  unknown instruction or potentially aliasing store. A later run starts with
  a fresh memory read. Partial or indirect writes must not be assumed disjoint.
- **Must:** leave the ordinary allocation available if the cache cannot be
  allocated without introducing spills; never overwrite a loop resident or
  a register reserved for an ABI or inline assembly.
- **Should:** prefer SI/DI for the cache when the existing loop-residency
  policy does not need them; the allocator remains responsible for safety.
- **Could:** extend the rule to wider values and other memory operands after
  their aliasing and profitability have been established.
- **Won't:** cache indirect, explicitly segmented, volatile/opaque accesses,
  carry cached values across blocks, or delay stores.

Given three unchanged reads separated by independent arithmetic and stores,
when the speed allocator runs, then only one load of that cell remains.
Given fewer than three reads, a barrier, or an overlapping write, then no
cache spans that boundary. Given optimization disabled or a non-speed
objective, then allocation retains its ordinary policy. Given insufficient
registers, then the original function remains available to the allocator.
Given a cache exit, then memory already contains the authoritative value:
the cache is read-only and needs no write-back.

The threshold is a conservative speed policy, not a byte-size claim.
Reference: Intel, *The 8086 Family User's Manual*, October 1979, instruction
set reference data (MOV register/register vs. register/memory). The
implementation is original and reuses the repository's existing machine
IR and allocation machinery; no third-party implementation is incorporated.
