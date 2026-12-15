# O0138 — Overlapping load combining

| | |
|---|---|
| **Status** | ⬜ Planned |
| **Stage** | Emitter |
| **Related** | [O0136](O0136-adjacent-access-merging.md), [O0137](O0137-load-widening.md), [O0047](O0047-ir-redundant-memory.md) |

## The idea

Repeated loads from **overlapping** addresses — `a(i)` and `a(i+1)`, or two byte
reads one apart — can be served by one wider load plus a shift or a mask. The
classic case is a sliding window: a filter that reads each element twice, once
as "current" and once as "previous".

## Applies to

```basic
DIM i%, a%(0 TO 999), d%(0 TO 999)
FOR i% = 1 TO 999
  d%(i%) = a%(i%) - a%(i% - 1)      ' every element is read twice
NEXT
```

## Today

Two loads per iteration, 1 998 loads for 1 000 elements.

## Planned

The previous element is already in a register from the last iteration — the
loop carries it forward:

```asm
    mov     dx, [bx]         ; a(i-1), carried from the previous iteration
Top:
    add     bx, 2
    mov     ax, [bx]         ; a(i) — one load
    mov     cx, ax
    sub     ax, dx
    mov     [di], ax
    mov     dx, cx           ; becomes a(i-1) for the next pass
```

One load per iteration instead of two.

## What it needs

- **Loop-carried value forwarding**: recognizing that a load's address in
  iteration *n* equals another load's address in iteration *n−1*, which is an
  induction-variable fact ([O0110](O0110-general-induction-variables.md)).
- A register to carry the value, and the prologue that primes it before the
  first iteration ([O0115](O0115-loop-peeling.md)).
- Alias safety: nothing in the body may write the array between the two reads
  ([O0060](O0060-memory-ssa.md)).


## Acceptance contract

- **Must:** for a straight-line counted loop with at least two proven iterations,
  forward a same-typed integer load whose address equals the other load's address
  on the preceding iteration. Prime the header phi with the original first
  element, then carry the surviving load on the backedge.
- **Must:** prove both byte ranges stay within ordinary compiler-owned storage;
  reject unknown roots, wrapping address arithmetic, device accesses, calls
  with unknown effects, and potentially aliasing writes. Do not introduce a
  memory access on a zero-trip path.
- **Must:** preserve observable output in both optimization modes.
- **Should:** run before native address induction so the existing affine
  analysis can prove the distance; remove the now-dead address arithmetic.
- **Could:** extend to variable trip counts with a guarded prologue.
- **Won't:** widen a memory access beyond the original byte ranges, or infer
  independence from two arbitrary pointers.

### Given / When / Then

- Given a word or byte sliding window over a bounded array, when optimized,
  then one body load remains and a header phi carries the preceding element.
- Given a descending window, the same distance-one rule applies with a negative stride.
- Given a zero/single-trip loop, out-of-bounds address, or a store that may
  change the reused value, then leave the original loads intact.
- Given initialized arrays and a separate output array, when executed with
  either optimizer mode, then the printed differences are identical.

Reference: [LLVM loop load elimination](https://llvm.org/docs/Passes.html)
uses distance-one forwarding for a related store-to-load problem. This pass
implements the load-to-load recurrence independently using the repository's
own affine and alias analyses; no external implementation is imported.
