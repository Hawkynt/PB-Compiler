# O0213 — Cross-procedure tail call

| | |
|---|---|
| **Status** | ✅ Implemented — near callee-clean stack tail transfers on x86-16 |
| **Stage** | IR middle end |
| **Source** | `Backend/InstructionSelector.TailTransfer.cs` — `FindTailTransfer`, `SelectTailTransfer`; `Backend/MachineEmitter.cs` — `EmitTailTransfer`; `Ir/Passes/TailRecursion.cs` — shared return/escape proof |
| **Gate** | `--optimize` |
| **Verified by** | `tests/diff/DIFF88.BAS`, `BackendCrossProcedureTailCallTests` (selection gates, unequal frames, deep mutual recursion, result and SP/BP preservation) |
| **Split from** | [O0014](O0014-tail-call-optimization.md) (self and cross-procedure forms) |

## What it is

A `SUB A` whose last action is `CALL B(args)` — B another in-module `SUB` — tears
down A's frame, lays B's whole call frame (return address + arguments) at A's
caller's pre-call SP boundary, and **jumps** to B's entry. B's own `RET nb` then
returns straight to A's caller: one frame and one return removed per tail call,
so mutual recursion runs in constant stack.

The teardown accounts for A's and B's argument-byte counts **independently** —
B's return-address slot lands at `[BP+2+(na-nb)]` — so the callee-cleans `RET n`
discipline stays balanced even when A and B take different argument bytes.

The IR path selects the same frame-reusing transfer after the middle end,
using the normal ABI argument staging. The machine return terminator carries
B's label and outgoing byte count. Emission retains BP even if ordinary
frame elision would otherwise apply, saves BP and the return address, copies
the staged words from high to low, and jumps to B's ordinary entry.

Mutual recursion no longer depends on successful inlining: the execution
fixture constructs separate functions and exercises both a larger and a
smaller outgoing signature. Inlining followed by self-tail recursion is
still an alternative.

## Sample

```basic
SUB Even(BYVAL n%)
  IF n% = 0 THEN PRINT "even" : EXIT SUB
  CALL Odd(n% - 1)           ' tail position
END SUB

SUB Odd(BYVAL n%)
  IF n% = 0 THEN PRINT "odd" : EXIT SUB
  CALL Even(n% - 1)
END SUB
```

## Why it is safe

The [O0014 contract](O0014-tail-call-optimization.md#cross-procedure-contract-o0213)
applies. The direct target must be defined in the same module; both signatures
must have a modeled near callee-clean stack ABI (BASIC, PASCAL or STDCALL),
and the result must be void or a directly forwarded 16-/32-bit integer.
No frame address may escape; NOINLINE targets, opaque bodies, error handlers,
non-local-jump callers, module entry and unsupported conventions retain
ordinary calls. Other target architectures are unchanged.
