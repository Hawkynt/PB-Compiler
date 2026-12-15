# O0124 — Loop tiling (blocking)

| | |
|---|---|
| **Status** | ⬜ Planned (no effect on a cacheless 8086; relevant from the 486 onward) |
| **Stage** | Mid-end |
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

## What it needs

- **A cache to tile for.** The 8086 and 286 have none; the 486 has 8 KB unified,
  the Pentium 8 KB + 8 KB. So the tile size is a per-target parameter and the
  transform must be off entirely for the earlier targets
  ([O0174](O0174-target-cost-models.md)).
- Dependence analysis ([O0172](O0172-loop-dependence-analysis.md)) to prove the
  reordering legal, and the same post-loop counter-value obligation every loop
  transform carries.
- Realistically this is the least valuable item in the loop family for a DOS
  target — listed for completeness, not for priority.
