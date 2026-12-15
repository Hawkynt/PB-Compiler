# O0388 — Tail-call layout

| | |
|---|---|
| **Status** | ✅ Implemented — standalone x86-16 procedure placement |
| **Stage** | Layout |
| **Source** | `Backend/TailCallLayout.cs` — `Order`; `CodeGen/CodeGenerator.cs`, `CodeGen/CodeGenerator.BackendGenerated.cs` |
| **Gate** | `--optimize`, standalone x86-16 |
| **Verified by** | `BackendTailCallLayoutTests`, `BackendCrossProcedureTailCallTests`, `tests/diff/DIFF88.BAS` |
| **Related** | [O0213](O0213-cross-procedure-tail-call.md), [O0385](O0385-cross-function-fallthrough.md), [O0381](O0381-branch-distance-minimization.md) |

## The idea

A tail call is a jump ([O0213](O0213-cross-procedure-tail-call.md)), so its
target should be **near**: a short jump instead of a near one, and — in the best
case — no jump at all
([O0385](O0385-cross-function-fallthrough.md)).

Mutual recursion makes this concrete: two procedures that tail-call each other
form a loop across a procedure boundary, and laying them adjacent turns that
loop into a short forward and a short backward transfer when both displacements fit.

## Applies to

```basic
SUB Even(BYVAL n%)
  IF n% = 0 THEN EXIT SUB
  CALL Odd(n% - 1)
END SUB
SUB Odd(BYVAL n%)
  IF n% = 0 THEN EXIT SUB
  CALL Even(n% - 1)
END SUB
```

## Placement contract

- **Must:** with `--optimize` on a standalone x86-16 image, use only selected
  cross-procedure tail returns (`Ret` with target label and outgoing byte count)
  as placement edges; do not infer them from ordinary calls or local jumps.
- **Must:** keep every entry label, frame, instruction and calling convention;
  preserve original order when disabled, without eligible edges, or when inline
  assembly makes module-level control flow opaque. External-call images and
  separately linked units retain their existing placement and relocation rules.
- **Must:** deterministically prefer lower total estimated tail-branch distance.
  Estimate offsets in machine-instruction units, including a per-entry unit;
  count each tail site once, or by its block execution count when available.
  Try moving the target immediately before or after its caller, accepting only
  strict improvements; ties retain the current order. Mutual tail edges both
  contribute, just like a loop's repeated transfers.
- **Should:** keep source and generated definitions within their existing emission
  regions; ignore targets outside a region. Let O0035 select actual branch widths
  from final byte offsets. No claim is made that every adjacent pair fits rel8.
- **Could:** use exact emitted byte sizes and cross-region placement in a later pass.
- **Won't:** remove the transfer itself (O0385), change the ABI, or reorder other
  targets or linker units.

## Given / when / then

- Given mutual tail recursion separated by a large unrelated body, when optimized
  placement runs, then the recursive pair is adjacent and the aggregate estimated
  tail distance decreases; ordinary calls do not become placement edges.
- Given the same selected bodies with placement disabled, an unknown target or
  opaque assembly, when ordering runs, then source order is unchanged.
- Given selected mutually recursive procedures with unequal frames, when emitted
  in the chosen order and executed, then the result and caller SP/BP are unchanged;
  the existing relaxation chooses short encodings where legal.

## Reference

Pettis and Hansen, [Profile Guided Code Positioning](https://doi.org/10.1145/989393.989433)
(PLDI 1990), procedure locality as a placement objective. The implementation is
original and uses repository machine IR and assembler fixups; no external code
or dependencies are imported.
