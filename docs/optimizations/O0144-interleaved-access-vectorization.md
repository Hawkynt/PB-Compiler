# O0144 — Interleaved-access vectorization

| | |
|---|---|
| **Status** | ✅ Implemented (byte-channel inversion and adjacent byte-pair arithmetic) |
| **Stage** | Native IR middle end + DOS runtime |
| **Source** | `Ir/Passes/PackedLoopVectorization.Interleaved.cs`, `Runtime/DosRuntime.Interleaved.cs`, `Backend/RuntimeAbi.cs` |
| **Tests** | `Ir/InterleavedAccessVectorizationTests.cs`, `CodeGen/InterleavedAccessExecutionTests.cs` |
| **Related** | [O0143](O0143-slp-vectorization.md), [O0026](O0026-auto-vectorization.md), [R0004](R0004-asm-intrinsics.md) |

## Specification

Interleaved records (RGB triples, stereo byte samples, XY pairs) are not
unit-stride arrays. A packed kernel may process several consecutive records
only when it can prove that the selected channels are independent between
iterations and every byte it reads or writes belongs to the same near object.

```basic
TYPE Rgb
  r AS BYTE
  g AS BYTE
  b AS BYTE
END TYPE
DIM img(0 TO 999) AS Rgb, i%
FOR i% = 0 TO 999
  img(i%).r = 255 - img(i%).r
NEXT
```

### Requirements (MoSCoW)

- **Must:** recognise constant-trip, forward, unchecked single-store loops
  updating one byte channel in place at stride 2, 3 or 4. Recognise byte
  inversion (including integer promotion followed by truncation and exact floating-point
  promotion followed by unsigned byte rounding) and
  pair-channel add/subtract/bitwise operations with the destination as left
  operand and the adjacent channel as right operand (commutative operations
  may be canonicalized in either order).
- **Must:** prove affine addresses without intermediate wrap, known near byte
  storage, in-bounds memory footprint and no extra memory accesses, calls,
  checks or escaping intermediate values. Preserve the final FOR counter.
- **Must:** gate on the native SPEED pipeline and packed integer target;
  use MMX or SSE2 (also on wider targets), scalar remainder and EMMS for MMX.
- **Must:** preserve untouched channels, byte wrap and the original observable
  output. Keep unsupported shapes and short loops scalar.
- **Should:** use unpack/pack to separate and reassemble two-channel
  arithmetic. For inversion, fuse the shuffle, operation and inverse shuffle
  into a repeating XOR lane mask: XOR commutes with permutation, so this is
  equivalent without paying the shuffle cost.
- **Could:** extend to additional element widths, strides and arithmetic chains.
- **Won't:** speculate through checks, unknown aliasing or dynamic trip counts.

## Cost and correctness

Use at least four complete vector groups (32 records on MMX, 64 on SSE2)
before paying the setup and shuffle overhead. A group processes one vector's
worth of records. A conservative scalar remainder for inversion leaves at
least one record, so a group beginning at the selected field never reads
beyond the last selected byte. Pair arithmetic loads only the two channels
of each proven pair. The packed operations wrap modulo 256; the scalar
remainder applies the identical operation. No timing guarantee is implied
by the static threshold.

## Observable behaviour (Given / When / Then)

- Given an eligible long RGB inversion, when optimized for speed on a packed
  target, then emit a grouped packed kernel and leave every other byte intact.
- Given adjacent independent byte channels, when computing a supported
  operation, then de-interleave, operate, re-interleave and preserve the
  second channel.
- Given a non-multiple trip count, then the scalar remainder produces the
  same bytes and final counter as the original loop.
- Given insufficient trips, unsupported target/operation, a non-affine or
  out-of-bounds address, or a loop with other effects, then keep the scalar loop.

References: [LLVM vectorizer cost model](https://llvm.org/docs/Vectorizers.html)
and [Intel instruction-set manuals](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html).
The implementation is repository-native; no external source code is reused.
