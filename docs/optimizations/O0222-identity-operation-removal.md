# O0222 — Fact-proven identity removal

| | |
|---|---|
| **Status** | ✅ Implemented — fact-proven bitwise and remainder identities, including nonliteral operands; demanded-bit identities under truncation |
| **Stage** | IR middle end |
| **Verified by** | `KnownBitsSimplifyTests`; `FactProvenIdentityTests`; `DemandedBitsTests`; `tests/diff/O0222.BAS` via `scripts/run-diff-tests.sh` |
| **Source** | `Ir/Passes/KnownBitsSimplify.cs`; `Ir/Passes/DemandedBits.cs` — `TryDropDiscardedBitOperation`; `Ir/Analysis/IrKnownBitsAnalysis.cs`; `Ir/Analysis/IrRangeAnalysis.cs` |
| **Gate** | `--optimize` |
| **Split from** | [O0016](O0016-value-fact-analysis.md) |

## What it is

An operation whose facts prove it changes nothing is not emitted — only its
operand is used:

| Operation | Proven by |
|---|---|
| `x AND m` | every possibly-one bit of x is known one in m |
| `x OR m` | every possibly-one bit of m is known one in x |
| `x XOR z` | every bit of z is known zero |
| `x MOD k` | the non-negative dividend's maximum is strictly below the positive divisor's minimum |

Neither side has to be a literal: the mask may be any expression whose bits are
known (`m% = n% OR 255` is not a constant, yet its low byte is provably all
ones), and the bitwise operators are symmetric, so either side may be the one
that disappears. Remainder is not commutative. Its proof uses intervals at the
operation's block, including dominating branch conditions, and respects the
opcode's signedness. Unknown or empty intervals, zero or negative divisors,
and a dividend possibly equal to the divisor are not sufficient proofs.

## Acceptance

- **Must:** Given either operand order and sufficient known bits, when the
  middle end simplifies an AND, OR or XOR, then the original surviving SSA
  value is used, with its result type preserved.
- **Must:** Given a non-negative dividend strictly below a provably positive
  divisor (including a nonliteral divisor), when remainder is simplified,
  then its dividend is used. Without that proof the operation stays, except
  for the existing sign-clear power-of-two reduction.
- **Must:** Given incomplete facts or an observable operand evaluation,
  preserve all observable effects, including calls and runtime checks.
- **Must:** Given the same portable BASIC program in any dialect, optimized
  and unoptimized execution produce byte-identical output against the genuine
  dialect oracle whenever its toolchain is available.
- **Won't:** Infer arbitrary algebraic correlations, change floating-point
  semantics, or introduce a new abstract domain.

## Sample

```basic
INPUT n%, q%
PRINT (n% AND 255) AND (q% OR 255)
PRINT (n% OR 1) OR (q% AND 1)
PRINT (n% AND 7) MOD 10
```

## Why it is safe

At source level only discardable expressions may be dropped outright. In SSA,
operand evaluation is already explicit: replacing uses of the identity result
does not erase its producers, move evaluation, or remove control-flow checks.
The existing effect-aware dead-code pass may subsequently discard unused pure
instructions, but must retain observable calls, I/O, and traps. All proof
queries precede graph mutation; unsupported bit widths and unknown facts cannot
justify a rewrite. The bitwise proofs follow the truth tables and the remainder
proof follows the integer remainder definition (see the
[LLVM language reference](https://llvm.org/docs/LangRef.html)); no external
implementation code is reused.
