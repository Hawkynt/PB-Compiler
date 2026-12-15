# O0160 — Call-site cloning by range, alignment and aliasing

| | |
|---|---|
| **Status** | ⬜ Planned |
| **Stage** | Whole-program transformation |
| **Related** | [O0069](O0069-dead-parameter-elimination.md), [O0158](O0158-interprocedural-range-propagation.md), [O0152](O0152-vector-alias-versioning.md) |

## The idea

When call sites disagree, merging their facts produces a weak common
denominator. Cloning keeps the facts sharp: emit a specialized copy of the
procedure for each materially different **shape** of call.

Three shapes are worth specializing on:

- **range** — one clone for the callers passing small values, one for the rest;
- **alignment** — an aligned clone that can use wide/vector accesses, and a
  general one;
- **aliasing** — a "no-overlap" clone guarded by a runtime range check at the
  call site, and a conservative one.

## Applies to

```basic
SUB Fill(a%(), BYVAL n%, BYVAL v%)
  DIM i%
  FOR i% = 0 TO n%
    a%(i%) = v%
  NEXT
END SUB

CALL Fill(small%(), 3, 0)          ' tiny
CALL Fill(big%(), 30000, 0)        ' huge
```

## Today

One body, optimized for neither: too small to justify unrolling, too large to
leave scalar.

## Planned

Two clones — the tiny one unrolled outright, the huge one vectorized or lowered
to `REP STOSW` — with each call site bound to its clone at compile time.

## What it needs

- A **cost model** for the size/benefit trade (cloning multiplies code), and a
  cap on the number of clones per procedure.
- The ownership condition from
  [O0018](O0018-interprocedural-constant-propagation.md): the compiler must own
  every call site, or the general body must remain.
- It composes with [O0069](O0069-dead-parameter-elimination.md), since a clone
  specialized on a constant usually no longer needs that parameter.

## Acceptance specification

### Must

- Analyze direct calls at their actual program point. Group calls by useful
  facts rather than caller identity; two different values proving the same
  callee comparison belong to the same shape.
- Keep the original signature, convention, evaluation order and general body.
  Rebind only calls whose facts prove every specialization in their clone.
  Decline malformed signatures, opaque callers/bodies and unsupported
  address representations. Recursion must remain general.
- Use the existing range, alignment, alias and cloning primitives. Integer
  comparisons must be decided over the entire interval, not a sampled value.
  Alignment must be a proven power-of-two minimum, not a guessed property
  of an allocation. Alias decisions must include the complete access widths.
- For runtime alias specialization, prove disjoint half-open byte ranges
  without address wraparound before dispatching to the fast clone; otherwise
  execute the unchanged fallback. Never re-evaluate argument expressions.
- Limit code growth deterministically and do not clone a generated clone.
  Do not clone where there is no distinct, usable fact or no estimated benefit.

### Should

- Let existing CFG, range, loop and dead-parameter passes clean up the clones.
- Prefer the most profitable shapes; retain a general path for unknown calls.
- Exercise observable output with optimization on and off, including different
  dialects where the source constructs are supported.

### Could

- Use measured call frequencies and target-specific code-size estimates.

### Won't

- Change external ABIs or assume that a near offset is a complete far address.
- Introduce new dependencies or an independent alias/range lattice.

## Behavioral scenarios

- Given two different small integer arguments and an unknown or large argument,
  when specializing a callee comparison, then the small calls share a clone
  with the comparison folded and the other calls retain correct behavior.
- Given a dominating alignment guard in a caller, when the callee checks that
  same alignment, then only calls proving the guard may bypass the test.
- Given a load separated from a prior load by a potentially aliasing store,
  when the call arguments are known disjoint, then the clone may reuse the
  earlier load; when they overlap or are unknown, the fallback must reload.
- Given a runtime overlap test, when the accessed byte intervals intersect or
  cannot be represented without overflow, then the general body executes.
- Given repeated runs, recursive calls, incompatible signatures or excessive
  body size, when cloning is considered, then the budget and safety rules
  remain in force.

## Reference / licensing

The [LLVM function specialization design](https://llvm.org/doxygen/FunctionSpecialization_8h_source.html)
(Apache-2.0 WITH LLVM-exception) and
[GCC IPA-CP profitability parameters](https://gcc.gnu.org/onlinedocs/gccint/General-Parameters.html)
(GCC implementation GPL; manual GFDL) describe bounded specialization and
benefit estimates. Use them as design references only; implement independently
using PB-Compiler's existing IR and analyses, not copied implementation code.
