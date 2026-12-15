# O0074 — Wider auto-vectorization

| | |
|---|---|
| **Status** | ✅ Implemented (full dialect oracle and wider execution validation pending) |
| **Stage** | Native SSA, DOS runtime |
| **Source** | `Ir/Passes/PackedLoopVectorization.cs`, `Ir/Analysis/IrLoopDependenceAnalysis.cs`, `Runtime/DosRuntime.Packed.cs`, `Backend/RuntimeAbi.cs` |
| **Tests** | `AutoVectorizeTests`, `PackedLoopVectorizationTests`, `AssemblerSimdTests` |
| **Related** | [O0026](O0026-auto-vectorization.md), [R0004](R0004-asm-intrinsics.md), [C0001](C0001-386-codegen.md) |

## Acceptance specification

**Must:** use the existing native SSA pass, target feature and SPEED gates;
preserve scalar results, the final FOR counter, error behavior, and unrelated
memory. A packed operation must have at least eight trips and one whole vector.
All addresses must be near, affine and non-overlapping or exactly in-place.
Integer arithmetic wraps at the declared lane width; no floating-point or
saturating reductions are permitted.

**Given** a constant counted loop over 1-, 2- or 4-byte integer elements,
**when** its sole store is an unchecked elementwise add or subtract,
**then** emit the corresponding packed lane operation for the declared SIMD
width and process the remainder in scalar order. Bitwise operations are also
lane-independent; word multiplication retains its existing support. For BYTE
add/subtract, PB's exact integer-valued floating-point intermediate followed
by a rounding conversion back to BYTE is also eligible: the operands are in
0..255, the intermediate is integral and in -255..510, and the final low
byte is identical to modular packed arithmetic. No general floating-point
expression or narrowing of a nonintegral value is allowed.

**Given** a loop-invariant word operand, **when** the same word operation is
applied to each source element, **then** broadcast the operand and preserve
operand order, including subtraction (a subtraction of a constant may already
have been canonicalized into addition of its modular negation). **Given** an associative integer
reduction, **when** the accumulator and its initial value are proven safe,
**then** combine partial lanes and the scalar remainder exactly once.

**Should:** recognize variable trip counts with a guarded runtime count and
compare/select loops with a proven equivalent mask. **Could:** extend
broadcasts and reductions to other supported lane widths. **Won't:** speculate
about aliasing, unchecked bounds, floating point reassociation or checked
arithmetic.

Reference: [Intel instruction set reference](https://intel.github.io/SDM/instruction/PADDB-PADDW-PADDD-PADDQ.html)
for packed wrap semantics; [LLVM vectorization overview](https://llvm.org/docs/Vectorizers.html)
for legality and scalar epilogues. No upstream implementation code is reused.

## Supported shapes

The existing [O0026](O0026-auto-vectorization.md) pass selects the widest
declared MMX, SSE2, AVX2 or AVX-512 integer vector. The runtime processes
complete vectors and then the remaining elements in scalar order.

| Loop shape | Lane width | Operations |
|---|---|---|
| `c(i) = a(i) OP b(i)` | 8, 16, 32 bits | Add, subtract, AND, OR, XOR; multiply at 16 bits |
| `c(i) = a(i) OP k` | 16 bits | Same word operations, invariant right operand |
| `s = s OP a(i)` | 16 bits | Add, AND, OR, XOR |
| `c(i) = min/max(a(i), b(i))` | Signed 16 bits | Compare/select of the two operands |
| Runtime-bound elementwise loop | Supported elementwise shapes | Same operations, with scalar fallback |

The word reduction starts with the first vector, folds the partial lanes
into the original seed, then processes the remainder. This works even for
AND, where zero is not the identity. MMX min/max uses compare and bitwise
selection; newer targets use packed signed-word min/max instructions.

For a runtime bound, the pass proves the stride and the declared storage
extent, guards the count against that extent and the profitability threshold,
and leaves the original scalar loop intact on the other branch. The final
counter is merged with the original exit value. Shifted overlapping slices,
nonaffine offsets, far pointers, device reads and unproven extents stay scalar.
The existing checked-word preflight of O0308 remains available; new shapes
do not remove checks. Floating-point reductions, variable-count reductions,
wider scalar broadcasts and general arbitrary compare/select arms are outside
this conservative recognizer.

## Verification

IR tests check the exact selected kernel, SSA validity, runtime guard and
unsafe overlap/extent rejection. Source-level tests compare observable MMX
output against scalar execution and inspect wider instruction encodings.
The full dialect corpus and actual SSE2/AVX2/AVX-512 execution remain to be
verified; instruction-byte assertions alone are not hardware execution.
