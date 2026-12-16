# O0344 — Floating-point reassociation

| | |
|---|---|
| **Status** | ✅ Implemented — local tree balancing and target-gated two-lane loop reductions |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/FpFastMath.cs`, `Ir/Passes/LoopUnroll.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Verified by** | `FpReassociationTests`, `LoopUnrollTests`, `BackendDialectDifferentialTests` |
| **Gate** | Optimizer + `$OPTIMIZE SPEED` / `-OZF` |
| **IR** | `FpFastMath` with `IrFastMathFlags.Reassociate`; subtraction additionally requires `NoSignedZeros` |
| **Related** | [O0120](O0120-multiple-accumulators.md), [O0121](O0121-reduction-tree-balancing.md), [O0061](O0061-reassociation.md), [O0312](O0312-parallel-reduction.md) |

## What is implemented

`FpFastMath` recognizes serial same-block IEEE floating expression trees of 4–32
leaves. Internal nodes must be single-use so the rewrite never duplicates work;
a shared intermediate becomes an opaque leaf instead.

Pure `FAdd` and `FMul` chains consume the explicit `Reassociate` permission.
Mixed `FAdd`/`FSub` trees additionally require `NoSignedZeros`, matching the
stronger legality condition used for general floating reassociation. The tree is
rebuilt only when its current dependency depth exceeds the balanced depth.

```text
(((a+b)+c)+d)  ->  (a+b) + (c+d)
(((a+b)-c)+d)  ->  (a+b) - (c-d)
```

The mixed add/subtract form carries each flattened leaf with its algebraic sign,
then rebuilds signed subtrees without inventing extra negation operations. This
preserves the original left-to-right term sequence while reducing dependency
depth. Once the replacement is wired in, the superseded single-use tree is
removed immediately rather than leaving a dead serial chain for a later DCE
sweep.

Every generated arithmetic instruction carries only the floating permissions
applicable to arithmetic; reciprocal and approximate-function permissions do not
leak onto the new nodes.

## Why SPEED only

Floating addition and multiplication are not generally associative. Balancing
changes rounding points, and reassociating subtraction also changes observable
signed-zero behavior unless that distinction has explicitly been waived.
Ordinary optimization therefore cannot perform this rewrite. `$OPTIMIZE SPEED`
grants the full fast-math contract, including `reassoc` and `nsz`, and the LLVM
backend emits those permissions explicitly.

## Loop reduction contract

Must: given an optimized SPEED function on a portable hosted machine target
(x86-32 or x64), a canonical unit-stride loop accepted by O0063, and an IEEE
SINGLE or DOUBLE accumulator updated only by one FAdd or FMul per iteration,
split at most one reduction into two independent accumulators across the four
existing body copies. The running accumulator must not be observed within
the loop except by its own update, and the update must feed only its latch phi.
The second operand must be independent of that accumulator. The direct SSA
update and the BASIC extended-precision form (FPExt, arithmetic, FPTrunc)
are both eligible; every cloned iteration retains its original storage-width
rounding, and the final combine uses the same arithmetic and storage widths.
Shared or observable conversion intermediates are not eligible. The original seed
and remainder belong to the first lane; the second starts at +0 or +1.
Combine once on the main-loop exit edge; the zero-trip guard bypasses the
combine. No extra body copies, calls or memory accesses are introduced.

Given a strict objective, an unsupported target, a non-IEEE type, a dependent
or observed running total, or a function with inline assembly or an error
handler, the split must not occur. Both Reassociate and NoSignedZeros are
required; the production gate supplies the full SPEED contract.

Should: use the existing bounded unroller and its SSA repair, with a single
extra loop-carried value to bound register pressure. Small constant loops
remain the responsibility of full unrolling and local tree balancing.
For a larger constant-bound loop (more than 16 trips), permit the same
four-copy unroll only when CountedLoop proves the complete trip count and an
eligible floating recurrence exists. Other loop shapes remain serial when
the unroller cannot prove the required shape and trip behavior.

Could: extend to other profitable targets or more lanes with target-specific
cost evidence. Won't: introduce workers, rewrite strict floating-point
reductions, or promise bit-identical results for arbitrary SPEED inputs.
The oracle must match on exactly representable test data in both modes and
on all strict inputs; relaxed reassociation can change rounding by design.

Reference: [LLVM vectorizer reductions](https://llvm.org/docs/Vectorizers.html)
and [fast-math flags](https://llvm.org/docs/LangRef.html#fast-math-flags).
The transform is original repository code following the documented semantic
contract; no external implementation or dependency is incorporated.
