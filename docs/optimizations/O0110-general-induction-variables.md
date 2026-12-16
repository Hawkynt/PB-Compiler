# O0110 — General induction-variable strength reduction

| | |
|---|---|
| **Status** | 🟡 Partial — stored/returned same-width integer affine values with runtime start, step, base and stride, including decrementing counters; native near-pointer stepping. Runtime-stride address trees and values feeding comparisons remain |
| **Source** | `Ir/Passes/InductionVariableSimplification.cs` (O0062 constant path), `Ir/Passes/SymbolicInductionVariableSimplification.cs` (runtime coefficients, decrementing counters), `Ir/Analysis/IrScalarEvolution.cs`, `Ir/Passes/AddressInduction.cs` |
| **Gate** | `--optimize`; preheader and single latch, operands available in the preheader |
| **Verified by** | `GeneralInductionVariableTests`, `InductionVariableSimplificationTests`, `BackendDialectDifferentialTests`, `tests/diff/AFFINE.BAS` |
| **Stage** | Mid-end + emitter |
| **Related** | [O0030](O0030-induction-variable-strength-reduction.md), [O0111](O0111-redundant-induction-variables.md), [O0004](O0004-strength-reduction.md) |

## The idea

[O0030](O0030-induction-variable-strength-reduction.md) recognizes named loop
shapes: an element read, an element store, an accumulate. The general pass
recognizes the algebraic property — any expression of the form
`base + i * stride` where `i` is a loop induction variable is itself an
induction variable — and replace it with an incrementally updated value.

That covers what the shape recognizers miss: several arrays in one body,
multi-dimensional addressing, UDT-element strides that are not powers of two,
and expressions that are not array addresses at all.

## Applies to

```basic
TYPE Item
  a AS INTEGER
  b AS INTEGER
  c AS INTEGER
END TYPE
DIM list(0 TO 99) AS Item, i%, s%
FOR i% = 0 TO 99
  s% = s% + list(i%).b            ' stride 6, offset 2 — not a recognized shape
NEXT
```

## Without strength reduction

Each iteration recomputes `base + i * 6 + 2`, and 6 is not a power of two, so
the multiply survives strength reduction.

## With strength reduction

```asm
    lea     bx, [list+2]     ; base + field offset
Top:
    add     di, [bx]
    add     bx, 0006h        ; the whole address computation, per iteration
    ...
```

## Implementation

There is no separate O0110 pass; the work is shared with
[O0062](O0062-loop-restructuring.md) inside `ivsimplify`:

- `InductionVariableSimplification` reduces constant counted loops with
  constant coefficients, sharing recurrences between roots.
- `SymbolicInductionVariableSimplification` handles runtime start, step, base
  and stride. It expands the affine tree into an entry value and a delta,
  emits both once in the preheader, and carries the value in a new header phi
  advanced by one add in the latch. No trip count is needed: the identity holds
  modulo 2^w. Truncation is accepted; widening needs a proven non-wrapping
  range.
- Counters are taken from shared scalar evolution (`i = i + step`) or, for a
  decrement by a runtime amount that stays a subtraction in the IR
  (`i = i - step`), recognized locally with delta `0 - step`.

The original counter, its exit value and all loop exits are unchanged, so
early-exit and zero-trip loops keep their behaviour. The symbolic path rewrites
only complete values that are stored or returned. Counter-indexed address
trees stay intact for packed-loop recognition, native address induction
([O0030](O0030-induction-variable-strength-reduction.md)) and BASIC subscript
reconstruction; partial trees stay for idioms such as multiply-high division.

## Still planned

- Runtime-stride address arithmetic, which today relies on the native
  near-pointer transform and its invariant-base gates.
- Affine values whose users include comparisons or other non-store uses.
- Fusing a runtime base with a constant-path recurrence into one phi; today
  `basis + i*6` keeps one add next to the reduced `i*6` recurrence.

## Requirements and acceptance

- **Must:** recognize same-type, fixed-width integer SSA expressions over a
  header phi with a unique entering edge and latch, including additive and
  subtractive invariant updates, runtime initial values, bounds and invariant
  strides. Compute the initial value and delta once on entry; carry the value
  through a phi and advance it with an add in the latch. A trip count is not
  required.
- **Must:** preserve all original counter updates, loop exits and observable
  checks, loads, stores and calls. Do not speculate trapping operations,
  widen across casts without a non-wrapping proof, or hoist memory loads.
- **Should:** leave one-add offsets alone when replacing them would add
  register pressure for no arithmetic saving; retain the existing constant
  recurrence sharing and native near-pointer stepping.
- **Could:** share more runtime-coefficient recurrences (O0111).
- **Won't:** infer non-affine recurrences, floating-point reassociations,
  multi-latch recurrences, or a changing array base.

For integer width w, with `i(n+1) = i(n) + step`, the identity
`f(i(n+1)) = f(i(n)) + stride * step` holds modulo 2^w.
Both the initial value and delta must have the original integer type.
Only addition, subtraction, multiplication by a loop-invariant operand and
in-range constant left shifts participate in the affine expression tree.
An invariant SSA operand must already be available at the entering edge.
An expression using two varying factors, an unsupported operation, a phi
edge use, or (on the symbolic path) any use other than a store or return is
left alone. Functions with error handlers or opaque inline
assembly retain the existing conservative gate.

The computation may be prepared even for a zero-trip loop because it is
pure, wrapping integer arithmetic. The new phi is auxiliary: the original
counter and exit values are not replaced. For memory accesses, an incremental
integer offset does not move the base calculation or access; the native
near-pointer transform retains its own invariant-base and pointer-width gates.

### Given / when / then

- Given a loop with a runtime start or limit, when optimizing a profitable
  scalar affine expression, then the original multiply leaves the body and
  the new phi carries the initial value and advances by the computed delta.
- Given a runtime base or stride, negative step, or wrapping integer result,
  when the recurrence is introduced, then its first and subsequent values
  equal the original expression at each iteration.
- Given a zero-trip loop or early exit, when optimizing, then the original
  control flow, counter and exit observations remain intact.
- Given a non-affine expression or a varying memory operand, when optimizing,
  then the expression is not converted into a recurrence.

Reference: [LLVM scalar evolution](https://llvm.org/doxygen/classllvm_1_1ScalarEvolution.html)
(additive recurrence model). The implementation extends the existing repository passes
independently; no external source code is reused.
