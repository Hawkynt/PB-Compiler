# O0248 — Branchless min/max

| | |
|---|---|
| **Status** | 🟡 Partial — the `MIN`/`MAX`/`MIN%`/`MAX%` intrinsics with all-INTEGER **or** all-LONG arguments fold with a signed compare (16-bit over AX, 32-bit over DX:AX) of any arity, and a hand-written `IF a > b THEN m = a ELSE m = b` diamond is recognized and folded to the same integer code; the true branchless (`CMOV`/mask) forms remain |
| **Stage** | Emitter |
| **Related** | [O0108](O0108-branchless-select.md), [O0119](O0119-reduction-recognition.md), [O0257](O0257-vector-minmax.md) |
| **Split from** | [O0108](O0108-branchless-select.md) |

## The idea

`IF a > b THEN m = a ELSE m = b` is a min/max, and every target has a cheaper
form than a branch: `CMP` + `CMOVcc` on a 686, `PMAXSW`/`PMINSW` in a vector
loop, and on an 8086 a mask built from the carry flag.

Recognizing min/max **by name** matters more than the generic select, because it
is the shape a reduction loop carries
([O0119](O0119-reduction-recognition.md)) and the one the packed instructions
implement directly.

## Applies to

```basic
DIM a%, b%, m%
IF a% > b% THEN m% = a% ELSE m% = b%
```

## Now

The `MIN`/`MAX`/`MIN%`/`MAX%` intrinsics, when every argument and the result are
`INTEGER`, fold with a signed integer compare rather than the x87 path they used
to take (each argument coerced to `DOUBLE`, `FCOM`/`FSTSW`/`SAHF`, the result
coerced back). The accumulator stays in `AX`; each further argument is compared in
`BX` and a `CMP`/`JGE`(max)/`JLE`(min) keeps the winner — any arity, ties keeping
the earlier accumulator exactly as the strict `Ja`/`Jb` FPU fold did. Optimize-gated,
so the faithful build keeps the x87 fold byte-for-byte (golden gate 250/250); the
optimization battery folds `MAX%`/`MIN%` over positives, negatives and a tie and
self-diffs under DOSBox with the optimizer on and off (identical output). This is
the integer reduction shape [O0119](O0119-reduction-recognition.md) carries, now
off the FPU.

All-**LONG** arguments fold the same way over `DX:AX`, with the candidate in
`CX:BX` and a signed 32-bit compare — the high words signed (`CMP DX,CX`), the low
words unsigned on the tie (`CMP AX,BX`) — keeping the larger or smaller, ties
keeping the accumulator. The 4-byte accumulator is preserved across each argument's
evaluation on the stack. Battery-verified (positive `MAX`, negative `MIN` across the
high-word sign boundary, and a same-high-word pair where the low word decides), self-
diffed under DOSBox on and off; the LONG `PRINT` still formats through the FPU, so
the self-diff is the correctness proof there rather than a `FILD`-absence assertion.

The **hand-written diamond** folds too: `IF a REL b THEN m = a ELSE m = b`
(`>`, `>=`, `<`, `<=`, either arm order, a constant in place of an operand for the
select form `IF a >= -9 THEN m = a ELSE m = -9`) is recognized in `EmitIf` and
lowered to exactly the intrinsic's integer `CMP`/keep — one store, no re-evaluated
arm. The **one-armed clamp** — `IF x > hi THEN x = hi` (no ELSE, a MIN) and
`IF x < lo THEN x = lo` (a MAX), the saturating form real code writes most, with a
constant or a variable bound — folds the same way: when the assigned variable is one
compared operand and the assigned value is the other, the store becomes
`x = MIN(x, bound)` / `MAX(x, bound)`. Both spellings are unit-tested byte-identical
to the `MIN%`/`MAX%` intrinsic and self-diffed under DOSBox (`chi`/`clo`/`chi2`).
The diamond and the clamp both fold at **LONG** width too — the recognizer keys off
the assigned variable's width (2 or 4 bytes) and folds to the 32-bit `DX:AX` compare,
storing the pair; byte-identical to the LONG `MAX` intrinsic and self-diffed under
DOSBox (`ldia`/`lclamp`). The operands must be pure (a variable read or a constant), since the branch
form evaluates the taken operand a second time in its assignment and the fold once;
a call operand keeps the branch (a regression test pins that the diamond then no
longer matches the intrinsic image). A numeric tie is a non-issue — the two operands
hold the same value, so either choice stores it. Verified byte-identical to the
`MAX%` intrinsic and self-diffed under DOSBox (`dmax`/`dmin`/`dclamp`, optimizer on
and off) in the battery.

## Still planned

- The `SELECT`/ternary spellings of the same idiom.
- The **true branchless** forms: `CMOVcc` on a 686 (encoding-verified only — DOSBox
  has no `CMOV`) and the 8086 carry-mask blend, chosen by the
  [O0174](O0174-target-cost-models.md) cost model (`PreferBranchless`), which keeps
  the compare-and-branch on the predictor-less early parts where it already wins.
- The `LONG`/`SINGLE`/`DOUBLE` argument forms, and packed `PMAXSW`/`PMINSW` in a
  vector loop ([O0257](O0257-vector-minmax.md)).

## What it needs

- A recognizer over the `IF`/`SELECT`/ternary spellings of the same idiom.
- Profitability: on an 8086 a predictable branch beats mask arithmetic, so the
  cost model decides ([O0174](O0174-target-cost-models.md)).
- Signed versus unsigned selection, and the `-32768` edge for the negated forms.

## Routed backend specification

The current implementation lives in `IrLowering.LowerMinMax` and
`InstructionSelector`, not the retired direct emitter.

### Requirements (MoSCoW)

- **Must:** identify integer selects whose arms are the two operands of an
  ordering comparison, including the already canonical intrinsic form.
  Preserve signed/unsigned ordering, including opposite-sign extrema and ties.
- **Must:** ask `TargetCost.PreferBranchless` and retain the existing selection
  when optimization is disabled, the cost model declines, or SIZE is selected.
- **Must:** select CMP/CMOVcc on P6, without an immediate CMOV source; before
  P6 use a carry-derived mask where the model approves. A signed carry comparison
  biases both words by XOR 8000h before the unsigned comparison. Never infer signed
  order from the sign of a wrapping subtraction.
- **Should:** extend the same rule to LONG and eligible SELECT CASE / conditional
  expression spellings, using the existing IR and preserving evaluation order.
- **Could:** use an equivalent floating-point conditional move only if its
  ordered/unordered and tie semantics are established.
- **Won't:** speculatively evaluate effectful arms or introduce packed vector
  lowering outside O0257.

### Observable behavior

- Given a runtime INTEGER min/max, when optimized for a profitable P6 target,
  then its selected word fold contains CMOVcc and no conditional jump.
- Given the same fold on a profitable pre-P6 target, then a carry mask selects the
  same word without a conditional jump; signed minimum/maximum and unsigned
  boundary values must agree with the original comparison.
- Given an early CPU, SIZE, or faithful build, then the existing branching form
  remains available and no unsupported instruction is emitted.
- Given a non-min/max select, then this rule does not alter it.

Instruction semantics reference: Intel SDM, [CMOVcc](https://intel.github.io/SDM/instruction/CMOVcc.html),
CMP and SBB. No external implementation code is reused.
