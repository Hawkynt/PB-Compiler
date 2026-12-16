# O0281 — Return structure reduction

| | |
|---|---|
| **Status** | ✅ Implemented — closed-caller hidden-result-buffer reduction for PB36 records and tuples; small multi-register results are handled by O0282 |
| **Stage** | Whole-program |
| **Source** | `Ir/Passes/ReturnStructureReduction.cs`, `Ir/IrLowering.cs`, `CodeGen/CodeGenerator.Backend.cs` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/ReturnStructureReductionTests.cs`, `ReturnStructureReductionPipelineTests.cs`, `ReturnStructureReductionSourceTests.cs` |
| **Gate** | `--optimize`, `IrModule.OwnsProcedureAbi` |
| **Related** | [O0280](O0280-argument-structure-reduction.md), [O0102](O0102-return-value-forwarding.md), [O0282](O0282-internal-calling-convention.md) |

## The idea

A `FUNCTION` returning a `TYPE` by value (or a tuple —
`FUNCTION DivMod(...) AS (LONG, LONG)`) writes the aggregate through a hidden
structure-return buffer. When callers only ever read one or two fields, stores
to the remaining regions are unnecessary. Once those stores disappear, ordinary
DCE can also remove the pure computations that existed only to produce them.

Returning the surviving fields in registers is deliberately separate and implemented for small hidden-buffer producers with every transported word written on every returning path. That
changes the internal ABI and belongs to [O0282](O0282-internal-calling-convention.md).
O0281 keeps the existing `$sret` convention intact and reduces the work done
behind it.

## Applies to

```basic
TYPE Stats
  total AS LONG
  count AS LONG
  worst AS LONG
END TYPE

FUNCTION Analyze(a%()) AS Stats
  ...
END FUNCTION

DIM s AS Stats
s = Analyze(data%())
PRINT s.total                ' only .total is ever read
```

For an IR-level `$sret` producer, if every direct caller reads only the region
holding `total`, writes to `count` and `worst` are removed. A side-effect-free
producer chain for those fields then dies in normal DCE; a call used to compute
one of them remains, because removing the result store does not make the call's
side effects unobservable.

## Proof boundaries

The pass applies only when the module can prove the complete observation set:

- the module owns every procedure's callers; separate compilation, unknown indirect calls,
  and inline assembly anywhere prevent an incomplete caller census; far-entry targets
  are excluded individually;
- the candidate is a defined `void` function with a trailing pointer parameter
  named `$sret`;
- every use of that function is a direct call from a function still present in
  the same module;
- every call supplies a same-sized local `alloca i8, N` as the result buffer;
- result-buffer uses are only constant byte-offset GEPs and scalar loads/stores;
- the buffer is not passed elsewhere, used as another argument of the same
  call, subjected to whole-object operations, or addressed dynamically;
- callee-side accesses through `$sret` obey the same constant-region rules;
- error-handler and inline-assembly functions are excluded because their hidden
  control/memory effects invalidate the census;
- pointer-sized fields are conservatively excluded because target-neutral IR
  does not know their storage width.

Caller reads are unioned across all call sites. A region read by any caller —
or read internally by the callee — remains live. Region overlap is treated as
observation, so a narrower load overlapping a wider store keeps that store.

The native executable route establishes caller ownership; other IR consumers must
explicitly establish the same ownership contract before enabling this pass.

## Pipeline placement

`return-structure-reduction` runs before argument structure reduction and module inlining. Function-local
optimization runs before the module pass, but the result aggregate remains
materialized because passing it as `$sret` is an escape to local SROA/mem2reg.
O0281 then removes dead result stores and immediately triggers another function
fixpoint, allowing DCE/SCCP to collect newly dead producer chains.

It runs before SPEED inlining. Once an inliner absorbs the callee, the original
closed set of direct `$sret` calls may no longer exist, so doing the census after
inlining would miss the intended whole-program opportunity.

## Requirements and acceptance

- **Must:** Lower binder-resolved PB36 UDT and tuple results as a void procedure with
  its existing trailing `$sret` BYREF parameter; use the caller's assignment target
  directly, with no second result copy or scalar return. Explicit `EXIT FUNCTION`
  and fallthrough both return void. Native routing accepts this ABI.
- **Must:** Remove stores only when the complete caller census proves the region
  unobserved, preserving overlaps, internal reads, side effects and unknown callers.
- **Should:** Cover both named records and tuple destructuring with source-level
  lowering and observable execution tests, with optimization enabled and disabled.
- **Could:** Extend the region analysis to additional provably non-escaping layouts.
- **Won't:** Change the calling convention to multi-register returns (O0282), or
  assume opaque/dynamic accesses are safe. Earlier dialects do not expose PB36
  struct-return syntax; their existing behavior must remain unchanged.

Given a PB36 function returning two scalar fields and a caller observing only
one, when lowering and O0281 run, then the hidden-buffer ABI stays the same and
only the unobserved store disappears. Given both fields are observed, an escaped
buffer or a module without closed caller ownership, then required stores remain.
Given a program in either optimizer mode, then its printed output is identical
and matches the expected result.

Multi-register return of surviving word/LONG regions is performed separately by [O0282](O0282-internal-calling-convention.md) for proven small producers with all-path initialization.

## Reference model

[LLVM's SROA](https://llvm.org/doxygen/SROA_8cpp_source.html) uses the same conservative principle: only completely analyzable,
non-escaping aggregate storage is split into scalar regions. LLVM's argument
promotion documentation also calls out the symmetric stored-to-argument case as
conceptually return promotion, while leaving multiple-return calling-convention
work separate. O0281 follows those behavioral constraints independently rather
than copying implementation code. LLVM's current license is Apache-2.0 WITH LLVM-exception;
no external source or dependency is incorporated.
