# O0012 — Float demotion ("de-floating")

| | |
|---|---|
| **Status** | ✅ Implemented — exact integral resets, bounded counters and additive accumulators |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/FloatDemotion.cs` — `Run`, `MatchCounter`, `AccumulatorRange`, `Rewrite`; after `Mem2Reg` |
| **Gate** | `--optimize` |
| **Verified by** | `FloatDemotionTests`, `BackendDialectDifferentialTests`, `IrPassObservableEquivalenceTests`, `tests/diff/DIFF28.BAS`, `tests/diff/FLOATDEM.BAS` (both modes, all available dialect oracles) |
| **Related** | [O0013](O0013-promotion-lowering.md), [O0037](O0037-fixed-point-for-counters.md), [O0057](O0057-storage-narrowing.md) |

## Contract

PB defaults a bare variable name to SINGLE. The declaration, implicit or
explicit, does not prevent an internal representation change when all
observable values are preserved. After Mem2Reg, demote proven integral
SINGLE/DOUBLE SSA phis to signed i32. Subsequent storage narrowing may
choose a smaller representation.

### Requirements (MoSCoW)

- **Must:** demote constant-reset phis (every incoming value is an exact
  integer constant, including integer-to-float casts), bounded FOR counters
  and additive accumulators initialized to an integral constant. The
  accumulator's step may be an integral constant or the bounded counter
  (including exact precision conversions).
- **Must:** prove that the continuing edge of the header's actual branch
  controls the single back edge. A comparison used merely as a value is
  not a bound. Include the final, post-increment counter value and all
  partial accumulator sums, including zero trips and early exits.
- **Must:** preserve floating types at observable boundaries, integer
  conversion overflow behavior, comparison and subtraction operand order,
  and signed zero. Decline fractional, nonfinite, negative-zero or
  unbounded recurrence inputs and operations that cannot be represented
  exactly. Never touch error-handler or inline-assembly functions.
- **Should:** replace exact comparisons, arithmetic and integer conversions
  in the demoted cluster; retain float operations at unsupported boundaries.
- **Could:** use more precise range proofs for additional recurrence shapes.
- **Won't:** speculate on runtime trip counts, demote address-taken storage,
  change calling conventions, or recover arbitrary floating-point algebra.

## Proof

A counted loop has a constant start, nonzero step and constant limit within
±32767, with the step moving in the direction tested by its header. The
actual continuing edge must dominate the latch and recurrence update.
The number of permitted back edges is bounded by the trip count. For an
accumulator starting at A with step interval [L,H] and at most N
iterations, every partial sum is in
[A + min(0,N*L), A + max(0,N*H)]. For subtraction negate the step interval.
Use checked interval arithmetic; an unknown interval is not a proof.

Every integer in ±2^24 is exactly representable in binary32; use that
conservative bound for both SINGLE and DOUBLE and stay within signed i32 (including x87 expression intermediates).
Only rewrite arithmetic whose operands and result satisfy that proof.
A negative zero constant is not interchangeable with integer zero.
Add/subtract of exact integers with no negative-zero input preserves the
zero sign under the default rounding mode; multiplication and negation
need an additional sign check or an exclusively integer observation.
Do not replace an integer conversion unless the full range fits its
destination; leave the original conversion at the float boundary otherwise.

References: [IEEE formats (Oracle Numerical Computation Guide)](https://docs.oracle.com/cd/E77782_01/html/E77791/z4000ac019878.html)
and [LLVM Language Reference](https://llvm.org/docs/LangRef.html) for
floating arithmetic, ordered comparisons and conversion semantics.
The proof and implementation are specific to this IR; no external code
or dependency is required.

## Observable behavior (Given / When / Then)

- Given a branch merging integral resets, when optimized, then its float
  phi becomes an integer phi and every downstream value is unchanged.
- Given a bounded integral FOR and a SINGLE/DOUBLE total initialized to
  zero, when optimized, then the counter and total can use integer phis
  and additions while PRINT still receives the original float type.
- Given a fractional reset/step, a sum beyond the exact range, or a
  comparison that does not control the loop, when optimized, then the
  unsupported recurrence remains floating.
- Given a reversed comparison or subtraction, an out-of-range narrowing
  or a negative-zero input, when optimized, then operand order, conversion
  semantics and floating bits are preserved.
- Given any supported dialect and either optimizer mode, running the
  differential corpus must produce byte-identical observable output
  against the corresponding historical oracle.

## Sample

```basic
DIM i AS SINGLE
DIM total AS SINGLE
total = 0
FOR i = 1 TO 10
  total = total + i
NEXT i
PRINT total
```

The counter and total are integral throughout (including the final counter
value 11 and total 55). Integer phis and integer addition replace the x87
recurrence. At the output boundary a conversion to SINGLE retains the
original PRINT entry point and formatting; no integer-print substitution
is required. A fractional increment or a sum that cannot be proven exact
keeps the original floating operations.

## Limits

This pass is an SSA representation optimization, not a general-purpose
floating-point range analysis. Arbitrary expressions, aliased variables,
multiple-latch recurrences, MBF formats and unknown trip counts are outside
its proof. General value tracking belongs to [O0016](O0016-value-fact-analysis.md)
and storage narrowing to [O0057](O0057-storage-narrowing.md).
