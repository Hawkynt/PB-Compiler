# O0155 — Bit-plane and bit-sliced transformation

| | |
|---|---|
| **Status** | ✅ Implemented — private Boolean globals and source frame arrays, counted 16-bit Boolean circuits |
| **Stage** | Mid-end + emitter |
| **Source** | `Ir/Passes/BitPlaneTransformation.cs`, `Ir/Passes/BitsetSubstitution.cs` |
| **Gate** | `--optimize`, owned native frame or global layout |
| **Verified by** | `BitPlaneTransformationTests` (scalar oracle), `DataRepresentationOptimizationTests` (scalar bitset conversion), `BitPlaneDialectTests` (source output parity) |
| **Related** | [O0153](O0153-swar-arithmetic.md), [R0002](R0002-fast-graphics.md), [O0073](O0073-algorithmic-idiom-catalog.md) |

## The idea

When the elements are **Boolean** — a mask, a monochrome bitmap, a cellular
automaton state, a set membership array — one bit per element is the natural
representation, and every operation over them becomes a single wide bitwise
instruction over 16 or 32 elements at once.

The related **bit-slicing** transform goes further: represent N values by their
bit planes, so an operation on all N runs as a small circuit of bitwise
operations. It is the standard technique for cryptographic inner loops and for
cellular/graphics kernels — and it needs no SIMD hardware at all.

## Applies to

```basic
DIM i%, alive%(0 TO 999), next%(0 TO 999)
FOR i% = 1 TO 998
  next%(i%) = (alive%(i%-1) XOR alive%(i%+1))     ' rule 90, one cell per iteration
NEXT
```

## Before this pass

One INTEGER per cell, one iteration per cell — 16 bits of storage and a full
loop iteration to compute one bit of information.

## Word operation

```asm
    mov     ax, [si]         ; 16 cells packed as bits
    mov     bx, ax
    shl     ax, 1
    shr     bx, 1
    xor     ax, bx           ; 16 cells updated in one instruction
    mov     [di], ax
```

## What it needs

- A **representation change**, which is far more than a peephole: the array's
  storage, every read and write, and the boundary conversions all change. That
  makes it a whole-array analysis (all elements provably 0/−1, no address taken,
  no external exposure) rather than a local rewrite.
- The neighbour-shifting at word boundaries has to be exact, which is where a
  hand-written implementation usually gets it wrong.
- It overlaps [R0002](R0002-fast-graphics.md)'s planar EGA/VGA work, where the
  hardware layout is *already* bit-planed.

## Implementation contract

- **Must:** only change compiler-owned, zero-initialized INTEGER arrays whose
  complete visible access set proves 0/-1 values and excludes escaping addresses.
  An unsupported access or a non-Boolean store keeps the original layout.
- **Must:** recognize a straight-line counted unit-step loop with one destination
  store and a circuit of Boolean source loads or constants combined by AND, OR
  or XOR (including XOR with -1 for NOT). The destination must not alias any
  source. Support same-index and adjacent-cell reads.
- **Must:** pack cells in increasing bit order, 16 cells per word; preserve
  destination bits outside the loop, carry neighbor bits across word boundaries,
  and never access a word beyond the allocated packed array. Scalar reads return
  INTEGER 0 or -1; scalar writes update only their cell.
- **Must:** leave unproven loops (bounds, side effects, aliasing, opaque code,
  external storage) untouched and preserve the final FOR counter.
- **Should:** run only in the optimizing middle end, using ordinary integer IR
  so no SIMD or new runtime dependency is needed.
- **Could:** generalize to 32-bit words and multi-plane integer representations.
- **Won't:** change externally observable array ABIs or assume arbitrary
  INTEGER values are Boolean.

### Observable scenarios

Given distinct private Boolean arrays and a counted XOR neighbor loop, when
optimized, then the arrays use one bit per cell and the loop uses word Boolean
operations with cross-word carries. The scalar oracle and packed computation
agree at the first and last cells and across each word boundary.

Given a third stored value, a pointer escape, an in-place neighbor update or
unproven bounds, when optimized, then the transformation declines.

Reference: Stephen Wolfram, [Bitwise optimizations of cellular automata](https://www.wolframscience.com/nks/notes-2-1--bitwise-optimizations-of-cellular-automata/).
The word equations follow directly from the bit positions; no external source
code is reused.

The current implementation handles straight-line counted loops over private
globals and zero-initialized source frame arrays on closed x86-32/x64 native
targets, and private source frame arrays on the routed DOS backend. DOS globals
retain their independently defined source layout. Small kernels expand into ordinary IR operations; larger kernels use
a counted word loop with masked leading and trailing words. Adjacent-cell reads
merge carries from neighboring words. The existing scalar bitset pass supplies
the individual cell boundary conversions.

Recognition also runs before the ordinary loop unrolling and induction passes,
after promoting scalar slots, applying configured integer recovery and folding
proven checks in candidate functions.
The source-level activation fixture requires two 1000-cell arrays to shrink to
63 words on x86-32, x64, and the routed 8086 backend.

The source-level tests check the independently computed scalar results against
unoptimized execution and require byte-identical optimized output across all
19 advertised dialects and both flat native targets. Separate activation tests
assert the packed storage layout, rather than accepting output parity alone.
The first completed smoke run reported no failures in these fixtures; its two
failures concerned the pass-manager architecture, addressed separately.

The implemented scope is the Boolean-array contract (16 cells per word).
Multi-plane representations of arbitrary integer values, 32-bit packing and
additional storage ownership models remain extensions, not prerequisites for
this 16-bit transform. Unsupported cases retain their original representation.
The historical compiler differential battery and full CI tiers are separate
validation gates.
