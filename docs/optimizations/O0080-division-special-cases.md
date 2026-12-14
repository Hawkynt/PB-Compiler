# O0080 — Division and modulo special cases

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR middle end |
| **Gate** | `--optimize` (both size and speed objectives; existing unconditional identities also legalize faithful IR) |
| **Verified by** | `DivisionSpecialCasesTests`, `DivideByMinusOneTests`, `DivisionSpecialCasesExecutionTests`, `tests/diff-shared/DIFF139.BAS` |
| **Source** | `Ir/Passes/InstCombine.cs`, `Ir/Passes/DivisionSpecialCases.cs`, `Ir/IrConstFold.cs` |
| **Related** | [O0004](O0004-strength-reduction.md), [O0016](O0016-value-fact-analysis.md), [O0056](O0056-reciprocal-division.md) |

## Specification

Integer division truncates toward zero; a nonzero remainder has the dividend's sign.
All proofs concern the actual SSA arithmetic width after dialect-specific promotion,
not the declared width of a source variable.

| Given | When optimized | Then |
|---|---|---|
| `x \\ 1` or `x MOD 1` | the divisor is one | replace with `x` or zero respectively |
| signed `x \\ -1` | the dividend excludes its signed minimum | replace with `0 - x` |
| signed `x MOD -1` | the dividend excludes its signed minimum, or the wide software remainder can represent the result | replace with zero |
| `x \\ k` | all possible divisors are nonzero and every `abs(x) < abs(k)` | replace with zero |
| `x MOD k` | all possible divisors are nonzero and every `abs(x) < abs(k)` | replace with `x`, including negative dividends |
| signed `x MOD 2^n` | the dividend is provably non-negative and the divisor is a positive power of two | replace with `x AND (2^n - 1)` |

The divisor may be an SSA value rather than a literal. An interval whose
endpoints are both positive or both negative excludes zero; use its endpoint
nearest zero as the minimum magnitude. Compare magnitudes without overflowing
on MININT. A singleton divisor range also suffices for the unit and mask rules.
Unsigned division/remainder use unsigned ranges, never a signed reinterpretation.
If the facts cannot represent a range or establish the required proof, leave the
operation alone. A divisor that may be zero is not a candidate. Existing
language-level Error 11 guards and operand evaluation must remain intact.

For narrow signed division/remainder, MININT with divisor -1 can fault on
hardware IDIV even when only the remainder is used. Retain the operation when
that case remains possible. The DOS LONG/QUAD software remainder instead
computes zero, including MININT; the 386 fast path explicitly falls back to
software for that pair. Do not remove the signed division on a possible MININT.

## Priorities

- **Must:** all identities above, sound bounds at the use site, unchanged observable
  output and errors, and positive and negative regression cases.
- **Should:** use the existing interval/known-bits facade and existing IR operators,
  before general constant-divisor lowering.
- **Could:** simplify other divisors through additional abstract domains.
- **Won't:** introduce reciprocal algorithms, new dialect promotion rules or runtime
  ABI changes in this optimization.

## Example

```basic
FOR i% = 0 TO 99
  PRINT i% \\ 100, i% MOD 100, i% MOD 8, i% \\ -1
NEXT
```

The division and first remainder disappear, the second remainder is a mask,
and the last division is a negation. On x86-16 this can also make the software
divide helper unreachable and allow the linker to trim it.

## Validation

The shared differential battery is run against each staged vintage oracle by
`scripts/run-diff-tests.sh`, in faithful and optimized modes of the original
dialect. The NUnit execution test compares both modes in every advertised
dialect even when vintage toolchains are unavailable. The IR tests verify the
rewritten operation, strict magnitude boundaries, sign facts and the cases
that must retain a divide.

## References

The repository's dialect lowering and software divide implementation define the
arithmetic contract. The [Microsoft BASIC Language Reference](https://www.pcjs.org/documents/books/mspl13/basic/qblang/)
documents integer division and remainder; the [Intel IDIV reference](https://intel.github.io/SDM/instruction/IDIV.html)
documents the quotient-overflow exception. The algebraic rules are independently
derived from those semantics; no external implementation code or dependency is used.
