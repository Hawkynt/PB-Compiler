# O0169 — Returned-condition propagation

| | |
|---|---|
| **Status** | ✅ Implemented (owned word comparisons on pb36 native SPEED) |
| **Stage** | Whole-program + x86 instruction selection |
| **Source** | `Backend/ReturnedConditionPlan.cs`, `Backend/InstructionSelector.cs`, `CodeGen/CodeGenerator.Backend.cs`, `Ir/Passes/PrivateCallingConvention.cs` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED`, `pb36` only |
| **Verified by** | `ReturnedConditionTests`, `PrivateResultConventionTests` (selection and optimized/unoptimized execution; CI pending) |
| **Related** | [O0031](O0031-branch-fusion.md), [O0088](O0088-boolean-materialization-sbb.md), [O0021](O0021-register-parameters.md) |

## The idea

A `FUNCTION` that returns a truth value materializes PB's −1/0, returns it, and
the caller immediately tests it — the cross-procedure version of exactly what
[O0031](O0031-branch-fusion.md) removes within one procedure.

With an internal calling convention the compiler owns
([O0021](O0021-register-parameters.md)), such a function can leave its answer
**in the flags**, and the caller branches on them directly.

## Applies to

```basic
FUNCTION IsReady%(BYVAL s%)
  IsReady% = (s% AND 4) <> 0
END FUNCTION

IF IsReady%(state%) THEN PRINT "go"
```

## Without the optimization

```asm
IsReady:
    mov     ax, [bp+6]
    and     ax, 0004h
    jz      False
    mov     ax, 0FFFFh
    jmp     Done
False:
    mov     ax, 0000h
Done:
    ret     2
    ...
    call    IsReady
    or      ax, ax           ; and immediately test what was just built
    jz      Skip
```

## With the optimization

```asm
IsReady:
    mov     ax, [bp+6]
    test    ax, 0004h        ; the flags ARE the answer
    ret     2
    ...
    call    IsReady
    jz      Skip
```

## Safety requirements

- An **internal convention** that designates the flags as a result location, and
  the ownership proof that no external caller can see it
  ([O0021](O0021-register-parameters.md)).
- The `RET` must not disturb the flags — it does not — and neither may any
  epilogue code, which rules out frames with string cleanup.
- A fallback materialization ([O0088](O0088-boolean-materialization-sbb.md)) for
  callers that need the value rather than the branch.
- [O0282](O0282-internal-calling-convention.md) also gives a private function this flag result at the IR level
  when every caller immediately branches on the sole result (see
  `PrivateResultConventionTests`). `ReturnedConditionPlan` leaves such a function to that
  convention rather than planning it a second time.

## Acceptance specification

- **Must:** On the optimized native pb36 x86-16 SPEED path, a fully owned word
  predicate returning PB's -1/0 may return the comparison flags instead.
  Every normal return must be an integer comparison (possibly sign-extended
  from i1), with the same predicate. No flag-changing instruction may
  intervene between the comparison and return, or between the call and its
  immediate conditional consumer.
- **Must:** A direct call followed by a sole equality/inequality test against
  zero and its conditional branch consumes the returned flags, inverting the
  condition for equality. Other uses materialize the exact -1/0 at the call
  site using the existing comparison materializer.
- **Must:** Retain the numeric ABI for unknown/external callers, address
  escapes, indirect calls, inline assembly, error-handler paths, non-word
  results, mismatched return predicates, or caller stack cleanup that would
  destroy flags. The hybrid routing ownership check must deny specialization
  if any source body can still be emitted independently.
- **Should:** Reuse the comparison selector and Boolean materializer; model
  the flags dependency explicitly in machine IR so scheduling and peepholes
  cannot discard or overwrite it.
- **Could:** Extend to wide or floating predicates and heterogeneous return
  paths in a later optimization.
- **Won't:** Change the source language, public ABI, other targets or historic
  dialects.

### Given / when / then

- Given a closed word predicate and a branch-only caller, when selected with
  the optimization enabled, then the callee returns comparison flags and
  the caller branches without a numeric result or second comparison.
- Given an additional numeric caller, when selected, then that caller
  materializes -1/0 without changing the branch-only caller.
- Given an unowned or escaped procedure, or optimization disabled, when
  selected, then the numeric return ABI remains.
- Given true, false and signed boundary operands, when executed with
  optimization on and off, then observable output agrees byte for byte.

Reference: Intel 8086 Family User's Manual (October 1979), instruction set
reference: CMP sets arithmetic flags; MOV, POP, CALL and RET preserve them.
No external implementation code is required.
