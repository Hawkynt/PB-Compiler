# O0218 — Range-invariant comparison folding

| | |
|---|---|
| **Status** | ✅ Implemented — interval, known-bit and arithmetic congruence comparison folding |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/RangeCheckElim.cs`; `Ir/Passes/KnownBitsSimplify.cs`; `Ir/Analysis/IrValueFacts.cs`; `Ir/Analysis/IrCongruenceAnalysis.cs` |
| **Gate** | `--optimize` |
| **Verified by** | battery `InvariantComparisonFolded`; `KnownBitsSimplifyTests`; `RangeComparisonFoldingTests`; `BackendDialectDifferentialTests.Run_GivenRangeInvariantComparisons_ThenBothModesMatchTheExpectedOutput`; `tests/diff/O0218.BAS` (both modes for each available dialect oracle) |
| **Split from** | [O0016](O0016-value-fact-analysis.md) |

## What it is

A signed comparison against a constant whose answer is **invariant over the
proven range** folds to that constant boolean — in ordinary code, not only in a
branch condition.

It also folds equalities that **no domain** can satisfy: `(x \ 2) * 2 = 1` is
impossible by the known bits (the low bit is always 0), `x AND 12 = 5` by the
bits, and `(x AND 7) * 10 = 24` by the congruence (24 is even and lies
inside the interval [0,70], but is not a multiple of ten).

## Sample

```basic
DIM i%, f%
FOR i% = 0 TO 99
  f% = (i% < 1000)           ' always TRUE over [0,99]
  IF (i% \ 2) * 2 = 1 THEN PRINT "impossible"
NEXT
```

## With the optimizer

```asm
    mov     ax, 0FFFFh       ; the comparison folded
    mov     [f], ax
    ; the impossible IF is not emitted at all (O0002)
```

## Why it is safe

The fold requires the result to be the same for **every** value in the range —
an over-approximated range is therefore still sound, since a wider range can only
make the invariance harder to prove. `IrValueFacts.DecideInteger` folds an equality
or inequality as soon as any one domain excludes the candidate. A surviving value is not proof of equality.

## Acceptance contract

- **Must:** Given an integer comparison whose interval, known bits or arithmetic
  congruence excludes the candidate, when optimized, then replace every use
  (including ordinary boolean values) with the appropriate IR boolean.
- **Must:** Given a potentially wrapping operation, retain only congruences
  compatible with its fixed-width modulus. In particular, a wrapped multiple
  of ten need not be divisible by five. Preserve observable traps and side effects.
- **Must:** Given an attainable or unknown candidate, leave the comparison
  unchanged unless another domain decides it. Both operand orders are supported.
- **Should:** Propagate congruences through integer addition, subtraction,
  multiplication, compatible casts, selects and acyclic phi inputs; fall back
  conservatively on unsupported operations or cyclic/deep expressions.
- **Could:** Extend precision across loop recurrences in a later analysis change.
- **Won't:** Re-implement the domains or model floating-point congruences: the
  congruence facts are those of O0016's reduced product (`IrCongruenceAnalysis`),
  which this entry only consumes through `IrValueFacts`.

For a congruence `v ≡ r (mod m)`, modulus one means unknown and modulus zero
means exact. Joining facts takes the greatest common divisor of both moduli
and their residue difference. Arithmetic retains the mathematical modulus only
when the operand ranges prove that the result fits its type; otherwise intersect
it with the power-of-two wrap modulus using gcd. Oversized moduli are also
weakened to keep arithmetic bounded. No new runtime dependencies.

Reference: P. Granger, [Static analysis of arithmetical congruences](https://doi.org/10.1080/00207168908803778).
The transfer rules are independently derived from modular arithmetic; no external
implementation is copied.
