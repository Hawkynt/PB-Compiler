# O0223 — Fact-proven constant result

| | |
|---|---|
| **Status** | ✅ Implemented — known-bit and overflow-safe congruence result folding |
| **Stage** | IR middle end |
| **Verified by** | `KnownBitsSimplifyTests.Fold_GivenAMaskSelectingOnlyKnownZeroBits_ThenTheAndIsZero`; `FlatTargetRuntimeTests` (`known-bits`, held to DOS); `FactProvenRemainderTests`; `BackendDialectDifferentialTests.Run_GivenFactProvenRemainders_ThenBothModesPrintTheSameBytes` |
| **Source** | `Ir/Passes/KnownBitsSimplify.cs`; `Ir/Analysis/IrKnownBitsAnalysis.cs`; `Ir/Analysis/IrCongruenceAnalysis.cs`; `Ir/Analysis/IrRangeAnalysis.cs` |
| **Gate** | `--optimize` |
| **Split from** | [O0016](O0016-value-fact-analysis.md) |

## What it is

An operation whose **result** the facts already know emits the constant — while
still evaluating the operand for its effects:

- `(x * 4) AND 3` is always zero, because the low two bits of a multiple of four
  are;
- `(x * 10) MOD 5` is zero when multiplication is exact (including a
  successfully checked product), because the congruence proves the multiple.
  Unchecked fixed-width wrapping can invalidate divisibility by five.

The second kind is where the **congruence** domain earns its place: no interval
and no bit pattern can see that a multiple of ten is also a multiple of five.

## Sample

```basic
DIM x%, a%, b%
INPUT x%
a% = (x% * 4) AND 3          ' always 0
b% = ((x% AND 255) * 10) MOD 5  ' always 0, even with overflow checks off
```

## With the optimizer

```asm
    ; x% is still evaluated if it could have an effect; the result is a literal
    xor     ax, ax
    mov     [a], ax
```

## Why it is safe

The operand is **still evaluated** (it may call a `FUNCTION` or raise a bounds
error) and only its value is discarded — the distinction from
[O0222](O0222-identity-operation-removal.md), where the operand is what
survives.

## Requirements and acceptance

- **Must:** Given a nonzero constant divisor and a proven constant residue,
  when the optimizer processes integer remainder, then replace the result with
  that literal, preserving calls, traps and other observable operand effects.
- **Must:** Given an operation or truncation that can wrap, retain remainder
  unless the modulus divides the wrap period (or an exact range proves no wrap).
  A successful checked-multiply guard may supply that range.
- **Must:** Given a signed remainder with a nonzero residue, fold only when
  the dividend's sign is known; zero is independent of sign. Never remove a
  possible divide-by-zero or signed division-overflow trap.
- **Should:** Propagate a requested modulus through integer constants, exact
  add/subtract/multiply and value-preserving integer casts; use range and
  known-bit facts rather than a second interval solver.
- **Could:** Extend congruence facts to cyclic phis and additional consumers
  separately under O0016.
- **Won't:** Assume mathematical arithmetic for unchecked machine integers,
  or introduce a target-specific operation or dependency.

## References

P. Granger, [Static analysis of arithmetical congruences](https://doi.org/10.1080/00207168908803778),
and the [LLVM Language Reference](https://llvm.org/docs/LangRef.html#mul-instruction)
for fixed-width arithmetic and remainder semantics. Independently derived
congruence rules; no external implementation code is reused.
