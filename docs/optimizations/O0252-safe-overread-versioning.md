# O0252 — Safe over-read versioning

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Emitter / DOS runtime |
| **Source** | `Runtime/DosRuntime.Strings.cs` — `EmitInstr`, `EmitScanChar`, `EmitVersionedCharScan` |
| **Verified by** | `SafeOverReadVersioningTests`, `tests/diff/DIFF122.BAS` |
| **Gate** | `--optimize` |
| **Related** | [O0139](O0139-alignment-versioning.md), [O0137](O0137-load-widening.md), [O0154](O0154-swar-search.md) |
| **Split from** | [O0139](O0139-alignment-versioning.md) |

## The idea

A widened load past the last element is only permissible when there is provably
**accessible padding** behind the data — otherwise it is a bounds violation or,
at a segment boundary, a genuine fault. Where the padding exists, the tail
disappears; where it does not, a scalar tail runs.

This is the safety condition that makes SWAR string scanning
([O0154](O0154-swar-search.md)) and load widening
([O0137](O0137-load-widening.md)) legal rather than merely usual.

## Applies to

```basic
DIM s$, i%
FOR i% = 1 TO LEN(s$)        ' a 2- or 4-byte read of the last byte over-reads
  ...
NEXT
```

## Safety prerequisites

- Knowledge of each storage class's **padding guarantee**: a string descriptor's
  allocation granularity, a static array's trailing slack, the segment end.
- A fallback tail whenever the guarantee is absent, and an explicit statement of
  the invariant in the runtime, so the allocator cannot later tighten allocations
  and silently break it.

## Requirements (MoSCoW)

- **Must:** A single-byte DOS `INSTR` search may read whole words within the
  remaining logical range. An odd last byte may share a word load with one
  padding byte only if the descriptor's exclusive end equals the current
  heap top and the end is within the allocator's reserved segment limit.
  Addition of start and count must not wrap. A padding byte is never a match.
- **Must:** Without that proof, use an exact scalar tail; an empty or exhausted
  range performs no payload load. Preserve the first 1-based matching
  position, start clamping, ownership and the result of the faithful build.
- **Should:** Share the emitted scan between the generic one-byte needle and
  the existing byte-needle entry. Do not change heap layout or capacity.
- **Could:** Extend the same proof to other storage classes and wider kernels
  once their backing-storage and lane-masking contracts are established.
- **Won't:** Assume padding for static arrays, arbitrary pointers, views or
  other targets; those keep their existing bounded accesses.

## Runtime invariant

The DOS string heap is one reserved 64 KiB segment. Ordinary, coalesced and
in-place allocations keep `rt_strtop <= FFF0h`; blocks themselves are packed
as a four-byte header followed by exactly their payload. Only the unused
suffix at the current heap top is padding for this optimization. Interior
blocks have no per-object padding guarantee. No allocation, compaction or
write is performed between the runtime proof and the scan. The extra byte
may contain arbitrary stale data and is never part of the logical search.

## Observable behavior

- Given an odd range at the heap top, when optimized, then the final word may
  include one readable padding byte, but a hit there returns no match.
- Given an odd interior range or a range at an unproven segment boundary,
  when optimized, then the final byte is scanned without over-reading.
- Given empty, even, odd, first/last-hit, repeated-hit and explicit-start
  searches, when run in either optimization mode, then the result agrees
  with the bytewise reference in every dialect.

## Implementation

The optimized single-byte branch of `rt_instr` and the existing `rt_scanchar`
entry share `EmitVersionedCharScan`. Complete words are scanned low lane first.
The odd tail is included in the word loop only when the heap-top proof succeeds;
otherwise it remains a byte comparison. A high-lane match is checked against
the logical end before it can become a result. The faithful runtime and
multi-byte searches are unchanged. Static arrays and other backing stores have
no new over-read permission.

## Reference

The implementation follows the runtime's existing descriptor and allocation
contract and the general dereferenceability requirement in the
[LLVM Language Reference](https://llvm.org/docs/LangRef.html#dereferenceable).
The emitter is original code; no external implementation is imported.
