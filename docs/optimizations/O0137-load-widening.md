# O0137 — Load widening across unrolled iterations

| | |
|---|---|
| **Status** | ✅ Implemented (full dword copy and bitwise packets on native 386+ SPEED) |
| **Stage** | Late native IR / emitter |
| **Source** | `Ir/Passes/UnrolledLoadWidening.cs`, `IrMiddleEndPipeline.RunNativeModule`, `Backend/InstructionSelector.cs` — `SelectLoad` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` + `$CPU 80386` or later |
| **Verified by** | `UnrolledLoadWideningTests` (unroll composition, packet shape, selection, legality, every dialect in both modes), `tests/diff/O0137.BAS` (PB oracle battery) |
| **Related** | [O0136](O0136-adjacent-access-merging.md), [O0007](O0007-loop-unrolling.md), [O0153](O0153-swar-arithmetic.md) |

## The idea

Load 32 or 64 bits **once**, then consume its lanes across several unrolled
iterations of a byte or word loop. Where the four operations can stay packed,
this is a genuine 4× on the memory side.

The warning attached to this idea is the important part: *"load four bytes and
run four bodies"* is **not** automatically faster. Extracting each lane back out
(`SHR`/`AND`/`MOV`) can cost more than the three loads it saved. It pays when
the lanes are processed **packed** — which is SWAR
([O0153](O0153-swar-arithmetic.md)) or SIMD
([O0026](O0026-auto-vectorization.md)), not scalar-with-extraction.

## Applies to

```basic
DIM i%, src AS STRING, total&
FOR i% = 1 TO LEN(src)
  total& = total& + ASC(MID$(src, i%, 1))
NEXT
```

## Scalar baseline

One byte load per iteration.

## Motivation: a future packed reduction (not extracted)

```asm
    mov     eax, [si]        ; four bytes at once
    ; SWAR: accumulate all four lanes without extracting them
    mov     ebx, eax
    and     eax, 00FF00FFh
    shr     ebx, 8
    and     ebx, 00FF00FFh
    add     eax, ebx         ; two 16-bit partial sums
```

## Generalization requirements

- **Alignment, bounds, aliasing, volatility and fault behavior** all have to
  permit the wide access — reading four bytes where the array has three is a
  fault or a bounds violation ([O0139](O0139-alignment-versioning.md) covers the
  versioning that makes it safe).
- A cost model that knows when extraction kills the win
  ([O0174](O0174-target-cost-models.md)).
- The packed consumption path: without
  [O0153](O0153-swar-arithmetic.md) or SIMD there is usually nothing to gain.

## Implementation contract

- **Must:** On the optimized native x86 SPEED path with 386 dword registers,
  combine four consecutive byte lanes or two consecutive word lanes in a
  straight-line unrolled body into a dword load per source and a dword store.
  Copy and lane-wise AND/OR/XOR need no extraction or cross-lane carry.
- **Must:** Prove every lane belongs to a bounded, ordinary, non-escaping
  allocation or global; each stream advances by exactly its element width.
  Reject shifted overlapping source/destination ranges, external scalar uses,
  intervening effects, device accesses, far pointers and opaque addresses.
  An exactly in-place stream is legal. Never read an incomplete packet.
- **Must:** Leave disabled optimization, non-SPEED objectives, older CPUs,
  arithmetic with cross-lane carry, and unproven patterns unchanged.
- **Should:** Reuse pointer identity, escape analysis and native register
  selection; do not introduce a runtime helper or an extraction sequence.
- **Could:** Extend to SIMD-width packets and packed reductions later.
- **Won't:** Speculatively overread, change fault order, or widen volatile I/O.

### Observable scenarios

Given consecutive private byte or word copy/bitwise lanes, when the native
SPEED pass runs on a 386 or later, then each full packet has one dword
load per source and one dword store, and the result bytes are unchanged.
Given a tail, a gap, overlap, an intervening call, an escaped object, an
external scalar use or an unsupported operation, when the pass runs, then
the unsafe packet is left scalar. Given the same code with optimization off,
then the native pipeline does not run this pass.

The original string sum above motivates packed reductions; it is not a
license to widen a string-runtime call or to extract four scalar lanes.
Such reductions require their own lane/carry and string-bounds proof.
Ordinary x86 near-memory accesses need no extra alignment guard on the DOS
target (unaligned dwords are legal); the exact packet footprint must still
fit the original object.

Reference material: [LLVM vectorizers](https://llvm.org/docs/Vectorizers.html)
for the distinction between loop widening and straight-line packing;
[80386 operand-size rules](https://pdos.lcs.mit.edu/6.828/2016/readings/i386/s16_02.htm).
The implementation is original and uses the existing LGPL repository
infrastructure, not third-party source.

## Implemented shape

The native pass recognizes a sequence such as two unrolled word iterations of
`c%(i%) = a%(i%) XOR b%(i%)`. Each stream covers precisely four bytes:

```asm
    mov     eax, [a]
    mov     ebx, [b]
    xor     eax, ebx
    mov     [c], eax
```

The 386 selector keeps these packets in native dword registers on SPEED.
The pass is late enough that constant counter offsets have already folded;
only full, same-block packets are eligible. It accepts both signed and
unsigned integer lanes because the supported operations are bitwise.
No code or library is imported. Dynamic-offset unrolls, reductions and
64-bit SIMD packets remain separate follow-up opportunities.
