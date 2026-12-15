# O0075 — Silent fixed-point arithmetic

| | |
|---|---|
| **Status** | 🟡 Partial — exact scaled SSA components and counted accumulators implemented; execution/oracle verification pending |
| **Stage** | Mid-end analysis + emitter |
| **Source** | `Ir/Passes/SilentFixedPoint.cs`, `IrMiddleEndPipeline.Standard` |
| **Gate** | `--optimize` |
| **Verified by** | `SilentFixedPointTests`, `IrPassObservableEquivalenceTests`, `tests/diff/FIXPOINT.BAS` |
| **Related** | [O0037](O0037-fixed-point-for-counters.md), [O0012](O0012-float-demotion.md), [O0016](O0016-value-fact-analysis.md) |

## The idea

Where float values provably carry a **constant scale** — monetary
`* 0.25` / `* 0.01` chains, interpolation accumulators, `FOR` loops with a
fractional constant `STEP` — the whole computation can run in scaled `LONG`
fixed-point, converting only at the observation boundary (`PRINT`, `STR$`, a
store to an escaping location).

This is the classic DOS demo-effect win: a `STEP 0.25` loop becomes an integer
counter with a 2-bit fraction, and the interpolation inside it becomes integer
adds.

## Applies to

```basic
DIM x, dx, i%
x = 0 : dx = 0.25
FOR i% = 1 TO 100
  x = x + dx
  PSET (i%, INT(x)), 15
NEXT
```

## Without the optimizer

Every iteration pays `FLD`/`FADD`/`FSTP` plus a truncation round trip.

## Equivalent scaled recurrence

```basic
DIM xFixed&, dxFixed&        ' scaled by 4
xFixed& = 0 : dxFixed& = 1
FOR i% = 1 TO 100
  xFixed& = xFixed& + dxFixed&
  PSET (i%, xFixed& \ 4), 15
NEXT
```

## Required proof

- A scale-inference analysis: propagate "this value is `k × 2⁻ⁿ`" through
  `+ - *` and constant `/`, and find the common scale for a connected component
  of values.
- **Bit-exactness must be provable**, not likely. Power-of-two scales are exact only when every intermediate fits the original
  floating significand and the LONG numerator. Decimal literals qualify only
  when their actual binary representation and every intermediate satisfy the
  same proof — otherwise the x87 original's rounding could
  differ by an ULP and leak into `PRINT` output.
- Conversion insertion at every observation boundary, with the same
  formatting-equivalence argument [O0012](O0012-float-demotion.md) relies on.

## Acceptance contract

- **Must:** Given an SSA arithmetic chain rooted in exact integer conversions
  or dyadic constants, when each intermediate is proven representable in its
  original floating type and a signed LONG numerator, then replace its
  arithmetic with scaled integer arithmetic and reconstruct the original
  floating value at every external use.
- **Must:** Given a simple counted-loop accumulator initialized and advanced
  by exact dyadic constants, when its full trip count bounds every update,
  then keep the recurrence in LONG and reconstruct the float for observations.
- **Must:** Given an unknown range, potential rounding, overflow, negative
  zero, unsupported divisor, hidden control flow or an unproved recurrence,
  leave the original arithmetic unchanged.
- **Should:** Preserve the original PRINT/STR$/store/return types and leave
  the faithful legalization pipeline unchanged.
- **Could:** Extend inference to additional CFG shapes and range facts.
- **Won't:** Approximate decimal arithmetic, change rounding modes or add
  runtime dependencies.

### Exactness

Use the representation `n * 2^-s` with integer numerator bounds. Align
addition and subtraction to the larger scale; multiplication adds the scales;
division by a positive integral power of two increases the scale. Require
each scaled numerator to fit signed LONG and, for SINGLE, the conservative
24-bit exact-integer interval. Restrict scale to 0..31, avoiding underflow and keeping alignment shifts
within LONG width. Use O0016's shared integer ranges at the conversion site.
Reject negative zero literals and products that could produce negative zero.
The observation conversion uses the original float type and an exact binary
scale, rather than changing the formatting routine. See
[NIST DLMF §3.1](https://dlmf.nist.gov/3.1) for binary floating-point precision.
No external implementation code is used.

## Implementation and limits

The analysis follows SSA def-use edges, including shared operands and values
across blocks. Each value carries its own binary-point position and numerator
interval. The rewrite materializes a single LONG numerator per selected value
and restores the original floating type at any use outside the component.
Precision conversions are transparent only if their destination also passes
the exactness test. A chain needs at least two arithmetic operations, so an
isolated scale conversion is not repeatedly rewritten.

A simple two-block counted loop uses the existing `CountedLoop` matcher.
The start, stride and final numerator bound all intervening updates. Running
and final observations are reconstructed independently; the recurrence itself
contains only a LONG phi and addition. Unknown or more complex recurrences,
arbitrary float leaves, unproved divisors and potentially rounded operations
are deliberately left alone.

The source-level FOR-counter optimization in O0037 remains independent.
`FIXPOINT.BAS` is shared by the available dialect oracle batteries and runs
with both `--optimize` and `--no-optimize` against the same oracle output.
The all-dialect execution test additionally compares the two compiler modes.
