# O0347 — Mixed-precision computation

| | |
|---|---|
| **Status** | ✅ Implemented — strict single-operation and zero-error dyadic expression narrowing |
| **Stage** | IR middle end |
| **Gate** | Ordinary optimizer for the exact cases |
| **Source** | `Ir/Passes/FpSimplify.cs` — `NarrowDemandedPrecision`, `NarrowExactExpressions`; `Ir/Analysis/FpExactPrecision.cs` |
| **Verified by** | `O0347MixedPrecisionTests`, `BackendDialectDifferentialTests`, `tests/diff/MIXPREC.BAS` (both explicit optimizer modes against available vintage oracles) |
| **Related** | [O0012](O0012-float-demotion.md), [O0057](O0057-storage-narrowing.md), [O0346](O0346-fp-classification-simplification.md) |

## What is implemented

The middle end recognizes a binary32 operation that was widened to binary64 and
immediately rounded back to binary32:

```text
fptrunc (op (fpext a:f32 to f64), (fpext b:f32 to f64)) to f32
```

for `op = fadd, fsub, fmul, fdiv`. Both source operands must be proven finite and
non-NaN; division additionally requires the divisor to be proven non-zero. The
sequence is replaced by the corresponding binary32 operation directly.

This is not an approximation. For round-to-nearest arithmetic, binary64's 53-bit
significand is sufficiently wider than binary32's 24-bit significand that double
rounding of addition/subtraction, multiplication and division of binary32 inputs
through binary64 is innocuous: rounding the binary64 result to binary32 produces
the same correctly rounded binary32 value as doing the operation directly in
binary32. The published proofs cover gradual-underflow cases as well.

The strict finite/non-NaN guard is deliberately stronger than the numerical
double-rounding theorem. It keeps NaN payload/signalling behavior out of the
rewrite; division also avoids the exceptional zero-divisor cases. Because the
accepted subset is bit-result preserving for ordinary IEEE values, it belongs in
normal optimization and does not require `$OPTIMIZE SPEED`.

## Requirements (MoSCoW)

- **Must:** preserve each observable IEEE result bit-for-bit, including signed
  zero, with ordinary optimization; the admissible error budget is zero.
- **Must:** propagate exactness through bounded dyadic expression trees and
  narrow eligible binary64 to binary32 and binary80 to binary64 operations.
  Keep the original result type at every external use by exact widening.
- **Must:** decline a node unless its operands and its result are proven
  representable at the narrower precision; do not assume cancellation of
  rounding errors or infer exactness from an interval alone.
- **Should:** use integer range facts and exact dyadic constants; support
  addition, subtraction, multiplication and division by a constant power of two.
- **Won't:** introduce an approximate error tolerance, change evaluation order,
  narrow arbitrary division, calls, loads, phis or unknown floating inputs, or
  change MBF storage or error-handler/inline-assembly functions.

## Expression proof

The pass also narrows wide arithmetic whose exact operands and exact result
fit the candidate format, even when the result is consumed at its original
width. It replaces that node with narrow arithmetic and exact widening.


A value fact is a non-negative integer bound B and a binary exponent E:
the value is an integer multiple of 2^E with absolute value at most B * 2^E.
Integer conversions seed the fact from their integer range (or type bounds);
finite constants seed it from their exact binary representation. For addition
and subtraction, align the two exponents and add absolute coefficient bounds.
Multiplication multiplies bounds and adds exponents. Division by an exact
nonzero power of two shifts the exponent. Exact widening retains the fact.

The fact fits a format with p significand bits if B <= 2^p, E is not below
its minimum subnormal exponent, and the bound's leading bit is within its
maximum exponent. This is sufficient, not necessary: every integer coefficient
in that interval is exactly representable. Zero has no exponent restriction.
Every intermediate must fit its declared format as well as the candidate
narrow format. Rewriting an operation does not move it across a rounding
boundary, and preserving the operator and its operand signs preserves signed
zero. A failed proof leaves the original operation untouched. The proof uses
integer arithmetic, not host floating-point estimates.

Given a bounded integer-derived expression with exactly representable dyadic
intermediates, when the pass runs, then eligible wide arithmetic is replaced by
narrow arithmetic and exact widening for the original consumers. Given an
intermediate outside the precision budget, unknown floating input, or a
non-power-of-two divisor, when it runs, then that operation retains its width.
Given an EXT expression satisfying the binary64 proof, when it runs, then its
arithmetic uses DOUBLE without changing the externally visible EXT value.

## Deliberate boundary

The single-operation theorem does **not** justify narrowing arbitrary expression
trees. The separate zero-error proof above must establish each intermediate;
accumulators with unknown loop-carried values and nonzero error budgets remain
outside the accepted domain.

The same theorem does not justify arbitrary `DOUBLE` arithmetic through x87
`EXT`: binary80 has 64 significand bits, far short of the precision required by
the general double-rounding guarantee. The separate exactness proof does apply
when every operand and result fits binary64.

The broader "this value is really an integer" case remains
[O0012](O0012-float-demotion.md).

## References / licensing

- Pierre Roux, *Innocuous Double Rounding of Basic Arithmetic Operations*, Journal
  of Formalized Reasoning 7(1), 2014. The paper formally proves the binary32 via
  binary64 result for addition/subtraction, multiplication, division and square
  root, including gradual-underflow cases. Published CC BY 3.0.
- LLVM Language Reference, floating-point semantics and `fpext`/`fptrunc`, used to
  cross-check the IR's round-to-nearest and NaN boundaries.

No external implementation code was copied or translated. The transforms and regressions are original code derived from the published
arithmetic theorem, exact binary representability, and PB-Compiler's existing
IR contracts; no dependency was added. The oracle runner exercises all dialect
batteries for which a vintage toolchain is available; absent oracles are not
counted as successful comparisons.
