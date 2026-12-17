# O0164 — Partial evaluation

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Whole-program transformation |
| **IR** | [`PartialEvaluation`](../../PowerBasic.Compiler/Ir/Passes/PartialEvaluation.cs) — standard optimized pipeline. |
| **Tests** | [`PartialEvaluationTests`](../../PowerBasic.Compiler.Tests/Ir/PartialEvaluationTests.cs), [`PartialEvaluationObservableTests`](../../PowerBasic.Compiler.Tests/Emit/PartialEvaluationObservableTests.cs), [`PARTIAL.BAS`](../../tests/diff/PARTIAL.BAS) |
| **Related** | [O0025](O0025-pure-function-folding.md), [O0018](O0018-interprocedural-constant-propagation.md), [O0160](O0160-call-site-cloning.md), [O0132](O0132-compile-time-loop-evaluation.md) |

## The idea

[O0025](O0025-pure-function-folding.md) folds a call only when **all** arguments
are constant and the whole body interprets. Partial evaluation is the general
case: specialize the procedure on the arguments that *are* known, execute the
part of the body that depends only on them, and leave the rest as residual code.

```
f(known, unknown)  ->  f_specialized(unknown)   ' with the known part pre-computed
```

## Applies to

```basic
FUNCTION Scale%(BYVAL mode%, BYVAL v%)
  SELECT CASE mode%
    CASE 0 : Scale% = v%
    CASE 1 : Scale% = v% * 2
    CASE 2 : Scale% = v% \ 2
  END SELECT
END FUNCTION

PRINT Scale%(1, n%)          ' mode% known, v% not
```

## Without partial evaluation

[O0018](O0018-interprocedural-constant-propagation.md) specializes the body only
if *every* call passes the same `mode%`; with mixed call sites, nothing happens.

## With partial evaluation

A clone specialized on `mode% = 1`, in which the `SELECT` is gone and the body is
a dynamic multiplication (eligible for later strength reduction):

```basic
FUNCTION Scale_mode1%(BYVAL v%)
  Scale_mode1% = v% * 2
END FUNCTION
```

## Specification

### Must

- Classify exactly typed scalar integer and floating-point literal actuals as
  static; all other actuals are dynamic. Group direct calls by their static
  parameter positions and bit-exact values, not by caller identity.
- When a group has both static and dynamic arguments and its facts are not
  shared by every call, clone the body, seed static formals with the literals,
  and retain only dynamic formals in their original order. Rebind exactly
  those calls and remove only the corresponding literal operands.
- Run SCCP, instruction combining, CFG simplification and DCE on the residual
  body using the existing IR semantics. Never interpret effects or dynamic
  expressions at compile time. Keep the general body for unmatched calls;
  recursive edges in the copy still target the general entry.
- Require owned procedure ABIs, visible direct calls and exact signatures.
  Decline declarations, varargs, NOINLINE, closure returns, opaque control
  flow, escaped addresses and unsupported cloning shapes.
- Bound specialization to three clones per original and 1024 instructions per
  module, charging existing residual bodies and the pre-simplification size
  of new clones; do not recursively specialize generated bodies.
  Use deterministic call order; decline rather than exceed the budget.

### Should

- Share a clone across identical static bindings; avoid duplicating a body
  for facts already available to O0018. Run in the standard optimized pipeline.
- Preserve the original calling convention and clone provenance for hybrid
  backend routing.

### Could / won't

- Could extend binding-time analysis to nonliteral ranges and bounded static
  loop interpretation. Won't speculate about memory or external effects.

## Observable behavior

- Given two calls from one caller with different static modes and a dynamic
  value, when specialized, then each matching residual body has no static
  dispatch and still computes with the dynamic value.
- Given repeated matching calls, then they share a clone; a fully dynamic
  call still targets the general entry.
- Given an opaque or unowned procedure, or an exhausted specialization budget,
  then calls remain unchanged.
- Given a program with mixed static/dynamic inputs and observable output,
  then the residual program produces the same output in both optimizer modes.
- The vintage PowerBASIC differential battery compares `PARTIAL.BAS` against
  the genuine compiler's `RESULT.TXT` output.

## Reference / licensing

Jones, Gomard and Sestoft, [Partial Evaluation and Automatic Program
Generation](https://raspi.itu.dk/people/sestoft/pebook/pebook.html), describes
specialization and residual programs. Use the repository's LGPL-3.0-or-later
IR machinery, not external implementation code; no dependency is required.
