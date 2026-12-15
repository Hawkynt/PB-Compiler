# O0110 — General induction-variable strength reduction

| | |
|---|---|
| **Status** | ⬜ Planned (specific array shapes are done — [O0030](O0030-induction-variable-strength-reduction.md)) |
| **Stage** | Mid-end + emitter |
| **Related** | [O0030](O0030-induction-variable-strength-reduction.md), [O0111](O0111-redundant-induction-variables.md), [O0004](O0004-strength-reduction.md) |

## The idea

[O0030](O0030-induction-variable-strength-reduction.md) recognizes named loop
shapes: an element read, an element store, an accumulate. A **general** pass
would instead recognize the algebraic property — any expression of the form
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

## Today

Each iteration recomputes `base + i * 6 + 2`, and 6 is not a power of two, so
the multiply survives strength reduction.

## Planned

```asm
    lea     bx, [list+2]     ; base + field offset
Top:
    add     di, [bx]
    add     bx, 0006h        ; the whole address computation, per iteration
    ...
```

## What it needs

- **Induction-variable detection** over the SSA form (a phi whose back-edge
  input is `phi ± constant`), plus derived-IV classification — the standard
  SCEV-style analysis.
- The loop-exit fix-ups the existing pass already handles: the counter's final
  value must be exactly what the rolled loop leaves.
- Alias safety: a stepped pointer is only valid while nothing can reallocate the
  array under it ([O0060](O0060-memory-ssa.md) makes that provable in general;
  the current pass gates on "no calls" instead).

## Requirements and acceptance

- **Must:** recognize same-type, fixed-width integer SSA expressions over a
  header phi with a unique entering edge and latch, including additive and
  subtractive constant updates, runtime initial values, bounds and invariant
  strides. Compute the initial value and delta once on entry; carry the value
  through a phi and advance it with an add in the latch. A trip count is not
  required.
- **Must:** preserve all original counter updates, loop exits and observable
  checks, loads, stores and calls. Do not speculate trapping operations,
  widen/narrow arithmetic across casts, or hoist memory loads.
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
An expression using two varying factors, an unsupported operation or a phi
edge use is left alone. Functions with error handlers or opaque inline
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
(additive recurrence model). Extend the existing repository passes
independently; no external source code is reused.
