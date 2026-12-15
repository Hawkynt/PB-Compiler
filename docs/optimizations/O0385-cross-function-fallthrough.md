# O0385 — Cross-function fall-through

| | |
|---|---|
| **Status** | ✅ Implemented for optimized standalone x86-16 source procedures |
| **Stage** | Layout |
| **Source** | `Backend/CrossFunctionFallthrough.cs` — `Plan`; `CodeGen/CodeGenerator.Backend.cs` — `EmitBackendProcedures`; `Asm/Assembler.cs` — `RunJumpRelaxation` |
| **Gate** | `--optimize`, standalone x86-16 |
| **Verified by** | `BackendCrossFunctionFallthroughTests`, `BackendCrossProcedureTailCallTests`, `tests/diff/DIFF88.BAS` |
| **Related** | [O0213](O0213-cross-procedure-tail-call.md), [O0388](O0388-tail-call-layout.md), [O0363](O0363-interprocedural-block-placement.md) |

## The idea

Where the ABI and the symbol rules permit, place two fragments so that execution
**flows directly** from one into the other without a jump at all. The clearest
case is the cross-procedure tail call
([O0213](O0213-cross-procedure-tail-call.md)): if `B` is laid out immediately
after `A`'s teardown, the `jmp B` disappears entirely.

## Applies to

```basic
SUB A
  ...
  CALL B(x%)                 ' tail call: becomes jmp B, or nothing at all
END SUB

SUB B(BYVAL x%)
  ...
END SUB
```

## What it needs

- Placeable fragments ([O0360](O0360-basic-block-fragments.md)) and the freedom
  to order procedures.
- The fall-through must be **the only way in** to that arrangement — B keeps its
  own entry label for other callers, so the merge is a layout adjacency, not a
  merged procedure.
- Alignment interacts: padding B's entry ([O0232](O0232-procedure-entry-alignment.md))
  would reintroduce the gap, so the two decisions have to agree.

## Contract (x86-16 standalone images)

- **Must:** with optimization enabled, form deterministic, acyclic chains of
  routed source procedures using only the final physical machine block's
  O0213 return-with-target terminator. Each procedure appears exactly once,
  and each entry has at most one fall-through predecessor. Existing ABI
  proof, teardown, argument staging, prologue and entry labels remain intact.
- **Must:** emit the ordinary explicit jump initially. Only the assembler's
  existing final jump relaxation may delete it, when the target is exactly
  the next instruction. Other callers still use the same entry label.
- **Must:** suppress procedure-entry padding on a chosen adjacency; otherwise
  retain the ordinary alignment policy. Disable placement for opaque inline
  assembly, ambiguous names, unoptimized images and separately linked images
  or units (their movable fragment metadata does not yet encode this edge).
- **Should:** preserve source order for unrelated chain heads; use source
  order to break competing incoming edges and cycles.
- **Could:** extend placement to generated definitions and profile-weighted
  edges when their final layout is modeled.
- **Won't:** change call selection, ABI, block order, external symbols or the
  relocatable format in this pass.

### Observable behaviour

Given separate A and B with a proved terminal transfer from A to B and B
initially before A, when optimized placement and assembly run, then A precedes
B and the jump is absent, while ordinary entry calls and the returned value,
SP and BP are unchanged. Given competing predecessors or a mutual recursion
cycle, only a linear chain is selected; the remaining transfers stay explicit.
Given a normal call, missing target, or disabled placement, the original
ordering and alignment remain. The existing DIFF88 oracle fixture exercises
the underlying tail-call semantics in both modes.

Reference: Intel JMP instruction semantics
(https://intel.github.io/SDM/instruction/JMP.html). The implementation uses
the repository's existing tail-transfer and relaxation machinery, not external
implementation code.
