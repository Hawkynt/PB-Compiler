# O0342 — Reciprocal square-root approximation

| | |
|---|---|
| **Status** | ✅ Implemented — SPEED requests target-selected binary32/binary64 reciprocal square-root estimates and refinement |
| **Stage** | IR middle end + target lowering |
| **Gate** | Optimizer + `$OPTIMIZE SPEED` / `-OZF` |
| **IR** | `FpFastMath`: canonical rsqrt gives `sqrt` `contract+afn` and its `FDiv` `arcp+contract+afn`; LLVM receives the complete pattern-specific permission set |
| **Source** | `PowerBasic.Compiler/Ir/Passes/FpFastMath.cs`, `PowerBasic.Compiler/Ir/LlvmEmitter.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Ir/FpRsqrtOptimizationTests.cs`, `ReciprocalApproximationTests.cs`, `BackendDialectDifferentialTests.cs`, `tests/diff/**/RSQRT.BAS` |
| **Related** | [O0341](O0341-reciprocal-approximation.md), [O0343](O0343-transcendental-specialization.md) |

## What is implemented

For the canonical `1 / sqrt(x)` shape the two operations carry the freedoms a
target optimizer needs to recognize reciprocal-square-root lowering:

- the `sqrt` call is permitted to participate in the contraction and to use an
  approximate implementation (`contract`, `afn`);
- the division is permitted to use a reciprocal, participate in the contraction,
  and use the approximate rsqrt path (`arcp`, `contract`, `afn`).

The extra permissions are shape-specific: ordinary division does not acquire `afn`,
and an unrelated math call does not acquire `contract`. `FpFastMath` also never
manufactures a permission that the selected optimization objective did not grant.

This matches current LLVM rsqrt formation: contraction legality is carried on both
the division and square root, while target lowering decides whether the available
accuracy contract permits a native estimate or requires a refinement sequence. The
target-neutral IR does not pretend that the 16-bit x87 has an rsqrt instruction.

```basic
DIM x!, y!, len!, nx!, ny!
len! = SQR(x! * x! + y! * y!)
nx! = x! / len!
ny! = y! / len!
```

Repeated division by the same computed length can additionally be reduced by
[O0345](O0345-common-denominator-factoring.md).

## Target estimate selection

The emitter adds `sqrtf` (binary32) and/or `sqrtd` (binary64) to the existing
LLVM function attribute `"reciprocal-estimates"` when a canonical reciprocal
square root has the full `arcp+contract+afn+ninf` division contract and
`contract+afn+ninf` on its matching LLVM square-root intrinsic. Existing
`divf` and `divd` requests remain intact; each kind is emitted once.
The attribute requests lowering, not a particular instruction or iteration
count. LLVM's target hook selects the estimate and refinement (or falls
back to exact operations if unsupported). As a function-level attribute,
it also permits the target to consider other legally annotated square roots
of that precision.

## Acceptance criteria

- **Must:** Given a fully relaxed canonical binary32/binary64 rsqrt, when
  emitted, then the matching square-root estimate kind is requested alongside
  the existing division kind.
- **Must:** Given strict or incomplete permissions, a non-unit numerator,
  a standalone square root, a runtime helper, or extended precision, then
  no square-root estimate request is introduced by that expression.
- **Must:** Given a function with both eligible precisions, then emit one
  attribute with all applicable kinds, without duplicates.
- **Must:** Preserve ordinary optimized and unoptimized BASIC output byte for byte.
  The dialect execution fixture checks both modes against exact values; the
  differential batteries compare the same program against the available genuine
  dialect oracles with both `--optimize` and `--no-optimize` (the fixture's
  `RSQRT.diff` sidecars, `modes: off on`), plus the optimized PB35 round-trip lane.
- **Could:** Verify selected machine instructions on supported hosted targets.
- **Won't:** Introduce a software approximation on x87 or force a fixed
  Newton-Raphson step count.

## References

- [LLVM fast-math flags](https://llvm.org/docs/LangRef.html#fast-math-flags)
- [LLVM TargetLoweringBase estimate attribute](https://llvm.org/docs/doxygen/TargetLoweringBase_8cpp_source.html)
- [LLVM TargetLowering square-root estimate hook](https://llvm.org/docs/doxygen/classllvm_1_1TargetLowering.html)

## Boundary

This pass does not manufacture a target-specific `rsqrt` intrinsic, nor does it
bypass PowerBASIC error behavior in strict mode. Without SPEED none of `afn`,
`arcp`, or `contract` is present, so the ordinary `SQR` + division semantics remain
required.
