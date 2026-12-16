# O0111 — Redundant induction-variable elimination

| | |
|---|---|
| **Status** | ✅ Implemented — affine integer step equivalence, invariant offsets and dominance-safe reconstruction |
| **Stage** | Mid-end |
| **IR** | `Ir/Passes/PhiCongruence.cs`, shared `Ir/Analysis/IrScalarEvolution.cs` and `Ir/Analysis/IrAffineStep.cs`; verified by `PhiCongruenceTests`, `OffsetInductionCongruenceTests`, `AffineInductionCongruenceTests`, `IrPassObservableEquivalenceTests` and `BackendDialectDifferentialTests` |
| **Related** | [O0110](O0110-general-induction-variables.md), [O0112](O0112-countdown-loop.md), [O0027](O0027-copy-propagation.md), [O0016](O0016-value-fact-analysis.md) |

## The idea

When two loop-carried variables advance in an affine relationship, a single
carried value may represent both. For example:

```basic
DIM i%, j%, a%(0 TO 99), b%(0 TO 99)
j% = 100
FOR i% = 0 TO 99
  a%(i%) = b%(j% - 100)
  j% = j% + 1
NEXT
```

With `j = i + 100`, the subscript simplifies to `i` and the second latch update
is unnecessary. The same proof applies to scaled and descending recurrences.

## Specification

For same-type integer additive recurrences in a natural loop with a unique
entering edge and latch, let their entry values be `a, b` and their invariant
steps be `p, q`. All arithmetic is in the IR's wrapping bit domain, modulo
`M = 2^width`.

```text
i[n] = a + n*p
j[n] = b + n*q
q = k*p (mod M)
j[n] = k*i[n] + (b - k*a) (mod M)
```

The step identity must hold for every possible value of the invariant operands,
not just for a guessed trip count or an ordinary signed division of constants.
For constant steps, solve the linear congruence: a solution exists precisely
when `gcd(p, M)` divides `q`. For symbolic steps, compare coefficients of
shared invariant SSA values and the constant term; every coefficient must
satisfy the same scale. Treat unsupported invariant expressions as opaque SSA
values. Recognize wrapping addition, subtraction, multiplication by a constant,
and in-range constant left shifts in those step expressions.

If the proof succeeds, calculate the invariant offset on the entering edge
(or fold it into a constant). Keep a deterministic surviving phi, use the
affine expression for the eliminated value, and remove its now-dead update.
The proof includes zero iterations, wraparound, and early exits without
changing the loop test, side effects, or the value observed after the loop.

### Requirements (MoSCoW)

- **Must:** preserve existing equal-phi and constant-offset behavior; prove
  scaled, negative, and symbolic-step equivalence in the wrapping integer
  domain (up to 64 bits), including nonconstant starts and modulo wrap.
- **Must:** preserve SSA dominance for ordinary and phi-edge uses, refuse
  unproved relationships, and skip functions with opaque control flow.
- **Must:** converge with O0062. Preserve a profitable carried recurrence if
  replacing it would add expensive arithmetic to the loop. A scale of one,
  negation with an offset, or a power-of-two scale with zero offset requires
  at most one arithmetic operation; reconstruct more costly affine values
  outside the loop when the update has no other users and all observations
  are ordinary exit uses.
- **Should:** share the natural-loop and additive-recurrence discovery already
  used by scalar evolution rather than introducing a second loop matcher.
- **Could:** extend the proof to additional recurrence shapes when their
  semantics and profitability are known.
- **Won't:** infer pointer, floating-point, cross-width, wider-than-64-bit,
  multi-latch or nonlinear recurrences, or assume no-wrap flags. General
  address induction and strength reduction remain separate optimizations
  ([O0110](O0110-general-induction-variables.md)).

### Observable behavior

- Given two equivalent recurrences, when the pass runs, then the redundant
  carried phi disappears and every body and exit observation is unchanged.
- Given a scaled recurrence whose only observations are after the loop, when
  the pass runs, then it reconstructs the value at those uses without adding
  loop work.
- Given distinct symbolic steps or an unsafe incoming edge, when the proof
  cannot establish equivalence, then the original phis survive.
- Given profitable strength-reduced body arithmetic, when the middle end
  reaches a fixed point, then the passes do not recreate each other's work.
- Given the portable BASIC affine-loop program in each dialect, when compiled
  with optimization disabled and enabled, then the executed output is
  byte-identical and agrees with the expected result.

## Why it is safe

The equal-phi pass uses optimistic congruence classes, splitting classes when
an incoming edge disagrees. This handles cyclic equality that pessimistic GVN
cannot establish.

The affine proof uses the entry identity and the modular step identity:
if `j = k*i + d`, then `j + q = k*(i + p) + d` because `q = k*p`.
No range or trip-count proof is needed. A header-local definition dominates
all valid ordinary uses and any phi incoming edge whose predecessor is
dominated by the header. Exit-only reconstruction uses the original phi's
dominance at each ordinary use.

The existing vintage-compiler differential runner also discovers `O0111.BAS`
under the PB35/PB36 and each available dialect battery in `tests/diff/`.
The fixture writes an induction value inside the loop and the scaled value
at exit to `RESULT.TXT` for the genuine-compiler comparison.

## References

- [Cornell CS 4120: induction variables](https://www.cs.cornell.edu/courses/cs4120/2026sp/notes.html?id=indvars)
  — affine induction families and elimination.
- [LLVM language reference](https://llvm.org/docs/LangRef.html#add-instruction)
  — fixed-width wrapping integer arithmetic without no-wrap flags.

The relation and congruence solver are independently derived from modular
arithmetic; no external implementation code or dependency is required.
