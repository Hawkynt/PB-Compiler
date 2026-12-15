# O0124 — Loop tiling (blocking)

| | |
|---|---|
| **Status** | ✅ Implemented (independent rectangular affine nests) |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/LoopTiling.cs`, `Ir/Passes/LoopInterchange.cs`, `CodeGen/TargetCost.cs` |
| **Verified by** | `LoopInterchangeTests.Tiling_*`, `LoopInterchangeLoweringTests.LoweredForNest_GivenTransposeWithPartialTiles_ThenBlocksAndPreservesSsa`, `BackendDialectDifferentialTests.Run_Given486SpeedTranspose_ThenBothOptimizerModesPreserveEveryElement`, `tests/diff/TILING.BAS` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` + `$CPU 80486` or later |
| **Related** | [O0122](O0122-loop-interchange.md), [O0172](O0172-loop-dependence-analysis.md), [O0174](O0174-target-cost-models.md) |

## The idea

Process a multidimensional array in blocks sized to the cache instead of in full
rows or columns, so a value loaded once is reused before it is evicted. The
classic case is a matrix operation where the natural loop order touches each
element of one operand a whole row apart.

## Applies to

```basic
DIM a%(0 TO 255, 0 TO 255), b%(0 TO 255, 0 TO 255), i%, j%
FOR i% = 0 TO 255
  FOR j% = 0 TO 255
    b%(j%, i%) = a%(i%, j%)      ' a transpose: every access misses
  NEXT
NEXT
```

## Required transformation

```basic
FOR ii% = 0 TO 255 STEP 16
  FOR jj% = 0 TO 255 STEP 16
    FOR i% = ii% TO ii% + 15
      FOR j% = jj% TO jj% + 15
        b%(j%, i%) = a%(i%, j%)  ' a 16x16 tile stays resident
      NEXT
    NEXT
  NEXT
NEXT
```

## Acceptance contract (MoSCoW)

- **Must:** On a 486 or later speed target, tile a proven independent rectangular
  two-level counted nest with conflicting memory strides. Use the existing
  O0122 affine/alias legality proof; reject unknown dependencies, external
  entries, escaping body values, observable control computations and wrapping
  counters. Preserve both FOR counters' final values.
- **Must:** Cover every original iteration exactly once, including partial
  edge tiles, with no overflow in tile-bound arithmetic. Disable on earlier
  CPUs, size/balanced objectives and unoptimized builds.
- **Should:** Choose a power-of-two square tile using a conservative fraction
  of the target L1 cache and the sum of accessed element widths. Require
  opposing stride preferences and more than one tile in both dimensions.
- **Could:** Extend to larger or imperfect nests and dynamic bounds when
  O0172 can prove their legality.
- **Won't:** Speculate on aliases or introduce runtime dependencies.

Given a rectangular independent transpose with non-divisible dimensions,
when the speed pipeline tiles it, then the tile-space loops enclose the
original point loops, all elements and final counters agree with the
original, and a second pass does not tile it again. Given an overlapping
write or a cacheless/size target, the pass leaves the nest unchanged.

Design references: [Intel cache blocking](https://www.intel.com/content/www/us/en/developer/articles/technical/loop-optimizations-where-blocks-are-required.html)
and [MLIR affine tiling](https://mlir.llvm.org/docs/Passes/#-affine-loop-tile).
The transformation is independently implemented for PB-Compiler SSA;
no external implementation code is reused.

## Implementation

The pass reuses O0122's counted-loop and affine address matcher rather than
assuming a source-level array layout. The byte range of each access must fit
inside a known allocation or global; each write is injective over the
rectangle, and distinct access sites involving writes must refer to proven
distinct objects. No dependence is inferred from a same-iteration alias
query. A pair of opposing stride preferences triggers blocking; otherwise
interchange remains cheaper.

The target model reserves 2048 bytes on a 486/Pentium and 4096 on P6, a
conservative fraction of representative L1 capacity. A square power-of-two
tile fits the sum of accessed element widths into that budget. Both dimensions
must span more than one tile. For two INTEGER accesses on a 486, the edge
is 16. The figures are a heuristic, not measured cycle estimates.

The tile-space headers each carry the current tile's start and calculate an
exclusive end. To avoid signed overflow at the last tile, clamp the start
against `final - edge * step` before adding the step. The point loops retain
their original body and increments and use those tile bounds. Positive and
negative constant steps are supported, including non-unit steps and
non-divisible dimensions. The original loop counters' final SSA values and
the inner counter's exit carrier are preserved; exit phis name the new
predecessor. Because point loops now have runtime tile bounds, the same
matcher cannot re-tile them. Run before induction simplification so affine
subscripts have not yet become additional loop-carried recurrences.

The implementation is deliberately conservative about side effects, unknown
object sizes, irregular nests, dynamic bounds, aliased accesses, escaping body
values, and wrapping address arithmetic. General nested direction vectors
remain part of O0172, not this pass.

The shared differential fixture deliberately uses PB 3.5-compatible source
without target-specific metastatements so the genuine compiler can compile
it. A separate PB36 execution test supplies the 486/SPEED directives;
the IR-level regression tests require the tiling transform itself to fire.

## Historical motivation

- **A cache to tile for.** The 8086 and 286 have none; the 486 has 8 KB unified,
  the Pentium 8 KB + 8 KB. So the tile size is a per-target parameter and the
  transform is off entirely for the earlier targets
  ([O0174](O0174-target-cost-models.md)).
- Dependence analysis ([O0172](O0172-loop-dependence-analysis.md)) to prove the
  reordering legal, and the same post-loop counter-value obligation every loop
  transform carries.
- Realistically this is the least valuable item in the loop family for a DOS
  target — listed for completeness, not for priority.
