# O0251 — Misaligned access versioning

| | |
|---|---|
| **Status** | ✅ Implemented (existing near packed kernels; wide execution verification pending) |
| **Stage** | Emitter |
| **Source** | `Runtime/DosRuntime.Packed.cs`, `Ir/Passes/PackedLoopVectorization.cs`, `Backend/RuntimeAbi.cs`, `Asm/Assembler.Simd.cs` |
| **Verified by** | `O0251MisalignedVersioningTests`, `O0251AlignmentFactsTests`, `AssemblerSimdTests`, `TextAssemblerTests`, `AutoVectorizeTests` |
| **Related** | [O0139](O0139-alignment-versioning.md), [O0130](O0130-trip-count-versioning.md), [O0026](O0026-auto-vectorization.md) |
| **Split from** | [O0139](O0139-alignment-versioning.md) |

## The idea

When alignment cannot be established statically, emit **two** paths and choose
at run time: an aligned fast path with wide or vector accesses, and an unaligned
(or scalar) fallback. One test on the pointer's low bits selects.

## Applies to

```basic
SUB Sum(a%(), BYVAL n%)      ' the array arrives BYREF: alignment unknown
  ...
END SUB
```

## What it needs

- The runtime test plus a code-size budget — two copies of every versioned loop.
- The **congruence** domain from [O0016](O0016-value-fact-analysis.md) to prove
  alignment statically wherever possible, so the versioning is only emitted when
  the fact is genuinely unavailable.
- Shares its machinery with trip-count and alias versioning
  ([O0130](O0130-trip-count-versioning.md),
  [O0152](O0152-vector-alias-versioning.md)) — one guard block, several
  conditions.

## Contract

- **Must:** for an existing SPEED-eligible near 16-bit packed array kernel on
  SSE2, AVX2 or AVX-512, dispatch once on the alignment of all three starting
  addresses, before accessing memory. Aligned vectors use aligned moves;
  the fallback uses unaligned moves (including a separate SSE2 right-hand load
  so legacy packed arithmetic never receives an unaligned memory operand).
- **Must:** test linear addresses, not just offsets, for widths above the
  DOS paragraph alignment (16 bytes). Both paths process only whole vectors
  and share the existing scalar remainder and overflow-preflight semantics.
- **Should:** use existing IR alignment facts to bypass the dynamic dispatch
  for a proven 16-byte-aligned ordinary call. A near offset alone cannot
  prove alignment above 16 bytes.
  This applies whenever the cost-selected kernel width
  ([O0147](O0147-vector-width-cost-model.md)) is 16 bytes, so an AVX target
  that chooses XMM for a short loop enters `rt_packed16_*_xmm_aligned`.
- **Could:** share further guards with future trip-count and alias versioning.
- **Won't:** expand loop eligibility to arbitrary BYREF aliasing, introduce
  padding/overreads, or duplicate caller loops. MMX needs no distinct aligned
  move; it and targets without SIMD retain their existing code.

Given an eligible loop and unknown alignment, when compiling for SSE2 or wider,
then both aligned and unaligned paths are emitted with one dispatch per call.
Given any misaligned operand, when the fallback executes, then the result and
scalar tail are identical to the original loop. Given a non-SPEED target or a
target without distinct aligned instructions, then no alignment dispatch is added.

Reference: Intel 64 and IA-32 Architectures Software Developer's Manual,
Volumes 1 and 2 (aligned/unaligned SIMD moves, legacy SSE memory operands,
and real-address mode segmentation). Existing assembler encoders are reused;
no third-party implementation code is imported.

## Implementation

The runtime shares one dispatch per invocation, two bounded vector-loop bodies
per packed operator, and a single scalar tail. The SSE2 aligned entry is also
available directly to the ordinary IR call when all three bases and initial
displacements are proven aligned. Checked calls retain the existing preflight
and use the shared dynamic entry after a successful scan. AVX2 and AVX-512
include DS in the low-bit test because paragraph alignment alone is insufficient.

The original vectorizer's loop eligibility and dialect gates are unchanged;
arbitrary BYREF aliasing and runtime trip counts remain separate optimizations.
The existing DOSBox runner executes MMX, not the wider instruction sets;
the wider paths are covered by encoding and IR tests; the alignment guard
itself is executed by the CPU8086 interpreter against segment/offset cases.
The SIMD bodies remain pending execution on a
suitable target and comparison with the dialect oracles.

The eligibility tests inspect actual calls in the lowered program, not the mere
presence of packed opcodes in its executable: with optimization disabled the
untrimmed runtime still contains unused packed routines. Alignment analysis is
owned by the function-pass executor and invalidated after each rewritten loop.
