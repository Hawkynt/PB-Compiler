# O0077 — Negation idioms

| | |
|---|---|
| **Status** | ✅ Implemented — native integer negation and double-negation identities |
| **Stage** | IR middle end and x86-16 instruction selection |
| **Source** | `Ir/Passes/InstCombine.cs`, `Ir/IrLowering.cs`, `Backend/InstructionSelector.cs` |
| **Tests** | `IrFNegTests`, `NegationIdiomTests`, `BackendFloatingNegationTests`, `tests/diff/NEGIDIOM.BAS` |
| **Related** | [O0076](O0076-algebraic-identities.md), [O0004](O0004-strength-reduction.md), [O0033](O0033-constant-store.md) |

## Specification

| Source | Becomes |
|---|---|
| Integer `0 - x` | `NEG` at native operand width |
| Integer `x * -1` or `-1 * x` | `0 - x` in IR, then native `NEG` |
| Integer `-(-x)` | `x` |
| IEEE unary `-(-x)` | `x` via two `IrFNeg` sign flips |

**Must:** given an integer of native byte or word width, when selecting zero
subtraction, then copy its operand into the destination and negate it, without
a zero load or subtraction. Preserve all modular results, including the minimum
signed INTEGER (`8000h`). Preserve the input if it has another use.
Given a LONG, preserve its full 32-bit modular result, including a borrow across
the two words and `80000000h`; use native dword negation when the existing
386 register policy permits it. Otherwise negate the low word and subtract
the high word from zero with the carry from that negation.

**Must:** given IEEE unary negation, preserve the sign bit semantics, including
signed zero and payloads; two sign flips cancel. Explicit floating subtraction
from positive zero must remain arithmetic, not be replaced with a sign flip.

**Should:** verify both optimizer modes and the advertised dialects against
observable output. The shared differential fixture is exercised in both modes
for each configured genuine compiler/interpreter; the execution fixture also
covers every advertised dialect, including those without a separate oracle.

**Could:** improve other targets using their own instruction selection rules.

**Won't:** redefine checked arithmetic, floating subtraction, or QUAD runtime
arithmetic as part of this native-width selection change.

## Examples

```basic
DIM x%, a%, b%, c%
a% = 0 - x%
b% = x% * -1
c% = -(-x%)
```

With optimization, the first two use the equivalent of `mov ax,[x] : neg ax`;
the last is a copy. Without the optimizer, explicit zero subtraction can still
use the same native instruction (instruction selection, not reassociation).
Integer identities operate modulo the IR width. Unary floating minus lowers to
`IrFNeg`, not `fsub 0.0, x`, and the x87 selector uses `FCHS`.

## References

- [Intel instruction set reference (NEG)](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html).
- [LLVM language reference (fneg)](https://llvm.org/docs/LangRef.html#fneg-instruction).

The instruction semantics are used as reference material; no external
implementation code is incorporated.
