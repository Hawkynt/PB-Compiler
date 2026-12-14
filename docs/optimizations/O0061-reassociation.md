# O0061 — Reassociation

| | |
|---|---|
| **Status** | ✅ Implemented — stable SSA-ranked, left-associated integer chains with width-correct constant folding |
| **Stage** | Mid-end, after mem2reg2 and before CSE/GVN |
| **IR** | `PowerBasic.Compiler/Ir/Passes/Reassociate.cs` in `IrMiddleEndPipeline.Standard()`; verified by `ReassociateTests`, `IrPassObservableEquivalenceTests`, `BackendDialectDifferentialTests`, `BackendOverflowTests` and `tests/diff/portable/REASSOC.BAS` |
| **Related** | [O0003](O0003-common-subexpression-elimination.md), [O0046](O0046-ir-gvn.md), [O0064](O0064-lea-fusion.md) |

## The idea

Integer addition and multiplication are associative and commutative modulo
2ⁿ; AND, OR and XOR have the same algebraic properties at fixed width.
Canonical trees expose equal subexpressions to GVN and group constants for
instruction selection. Subtraction by a constant is normalized by InstCombine.

## Applies to

```basic
DIM x%, y%, a%, b%
a% = x% + y% + 1
b% = 1 + (y% + x%)
```

Both expressions canonicalize to `(x + y) + 1`. GVN can reuse the first value.

## Requirements

- **Must:** Gather single-use, same-block, same-operator integer subtrees with
  identical operand/result types (1–64 bits). Rank nonconstant leaves by
  function-local SSA order (parameters, then block/instruction order), combine
  constant leaves modulo the result width, and put the combined constant last.
  Rebuild as a left-associated chain even when the original leaf order is
  already sorted. Two-leaf expressions need no rewrite for GVN, which already
  handles commutation.
- **Must:** Preserve casts, changes in width or signedness, shared values,
  explicit overflow-check control-flow boundaries, and floating-point
  operations. Checked arithmetic lowers to explicit checks, with shared
  intermediate results and separate continuation blocks; do not dissolve
  those checked chains. Skip functions with error handlers or opaque assembly.
- **Must:** Preserve use lists, dominance, result type, observable behavior
  and a stable fixed point. Limit collection to sixteen leaves.
- **Should:** Expose repeated prefixes and complete chains to GVN without
  leaving obsolete single-use arithmetic behind.
- **Could:** Extend safe collection across basic blocks given a separate proof.
- **Won't:** Reassociate floating point (see [O0344](O0344-fp-reassociation.md))
  or invent a new overflow model.

## Observable behavior

| Given | When | Then |
|---|---|---|
| Different permutations or parenthesizations of one integer chain | Reassociation then GVN run | One canonical value is reused |
| Several constants, including a wrapping sum/product | Reassociation runs | The last term is the width-normalized constant |
| A shared value, type conversion or overflow-check boundary | Reassociation runs | The boundary remains intact |
| A canonical tree or a floating-point chain | Reassociation runs again | No rewrite is reported |
| The same portable BASIC program | Compiled with and without optimization | Output agrees byte-for-byte with the dialect oracle |

Reference: [LLVM Language Reference — integer add](https://llvm.org/docs/LangRef.html#add-instruction)
and [mul](https://llvm.org/docs/LangRef.html#mul-instruction) describe the
fixed-width modular arithmetic identity. The implementation uses the existing
PB IR and constant-folding helpers; no external implementation is imported.
