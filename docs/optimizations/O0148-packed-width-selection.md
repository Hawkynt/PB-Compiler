# O0148 — Packed narrow vs widening vector arithmetic

| | |
|---|---|
| **Status** | ✅ Implemented for unsigned BYTE add/subtract and half-add loops |
| **Source** | `Ir/Passes/PackedLoopVectorization.cs`, `Runtime/DosRuntime.Packed.cs`, `Backend/RuntimeAbi.cs` |
| **Verified by** | `O0148PackedWidthTests` (MMX differential and SSE2 encoding checks) |
| **Stage** | Emitter |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0016](O0016-value-fact-analysis.md), [O0149](O0149-saturating-pack.md) |

## The idea

A byte-element loop can run at **16 lanes per 128-bit vector** if the arithmetic
stays in bytes, or at 8 lanes if each byte must be widened to a word first. The
choice is a value-range question: if the lattice proves no lane can overflow its
narrow width, the packed-narrow form is twice as fast; if it cannot, the values
must be unpacked, computed and repacked.

This is [O0016](O0016-value-fact-analysis.md)'s known-bits and interval domains
applied per lane — the same proof that already lets a 32-bit multiply run on the
16-bit ALU.

## Applies to

```basic
$CPU 80586 SSE
$OPTIMIZE SPEED
DIM i%, a(0 TO 999) AS BYTE, b(0 TO 999) AS BYTE, c(0 TO 999) AS BYTE
FOR i% = 0 TO 999
  c(i%) = (a(i%) \ 2) + (b(i%) \ 2)     ' each term <= 127: no byte overflow
NEXT
```

## Today

Previously the recognizer required 2-byte elements. It now also recognizes
unsigned BYTE add/subtract and two halved BYTE loads followed by addition.

## Specification (O0148)

Must: recognize unsigned BYTE near-array counted loops with one store and two
loads, for addition/subtraction, and addition of two unsigned halves. Reuse
O0026's speed/CPU gates, constant trip count, scalar remainder and final
counter handling. A surviving trap or unsupported expression stays scalar.
Reject shifted overlapping source/destination regions.

Given two BYTE loads divided by two (or a proven equivalent right shift),
when their sum is stored in BYTE, then the operand intervals [0,127] prove
the mathematical sum [0,254] fits; emit PADDB after per-byte logical shifts.
Given unbounded BYTE loads, when adding or subtracting, then zero-extend into
word lanes, compute, mask each word with 255 and PACKUSWB. Masking is essential:
PACKUSWB alone saturates and would not preserve scalar modulo-256 narrowing.
Given a partial final vector, execute the original byte operation for each
remaining element, without accessing beyond the trip count.

Should: exercise MMX execution against the unoptimized scalar build, including
255, carry/borrow, odd inputs, in-place and non-multiple trip counts; verify
SSE2 encodings. Could: use wider registers when their byte/word features and
instruction forms are available. The byte kernels use at most SSE2 (128 bits),
including on wider targets, to avoid assuming AVX-512BW from AVX-512F.
Won't: general expression trees, signed bytes, checked loops with surviving
traps, or saturating arithmetic (O0149).

Reference: [Intel instruction reference for PADDB](https://intel.github.io/SDM/instruction/PADDB-PADDW-PADDD-PADDQ.html)
and [Intel SDM](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html),
PUNPCKLBW/HBW, PSRLW, PAND and PACKUSWB. Original implementation using
existing assembler helpers; no external implementation code or dependencies.
