# O0014 — Tail-call optimization

| | |
|---|---|
| **Status** | ✅ Implemented — self tail recursion and near stack cross-procedure tail transfers on the x86-16 IR path |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/TailRecursion.cs` — `Run`, `TailSelfCall` (`tailrec`); `Backend/InstructionSelector.TailTransfer.cs` — `FindTailTransfer`, `SelectTailTransfer`; `Backend/MachineEmitter.cs` — `EmitTailTransfer` |
| **Gate** | `--optimize` |
| **Verified by** | `tests/diff/DIFF29.BAS` (self-recursion + blocked twins), `DIFF88.BAS` (mutual recursion, differing argument counts, a deliberately non-tail call), `BackendTailRecursionTests`, `BackendCrossProcedureTailCallTests` |
| **Related** | [O0006](O0006-inlining.md), [O0070](O0070-leaf-frame-elision.md) |
| **Split into** | [O0213](O0213-cross-procedure-tail-call.md) |

## What it is

A self-call in tail position — nothing
between it and the return, and the return passing on the call's own result —
becomes a loop. `TailRecursion` pushes a new entry block in front of the old
one, which becomes a loop header; each changing parameter turns into a phi taking the
original argument on the way in and the call's argument on the way round, and
the call plus its return become a branch back to the header. Unchanged parameters
remain invariant; [O0167](O0167-tail-call-fact-propagation.md) describes the
facts carried into the resulting loop. It is not a size
or speed optimization: without it a deep recursion overflows the stack.

Recursion then runs in **constant stack space**: a 60 000-deep tail recursion
completes where the genuine compiler's default 2 KiB stack dies at about 170
frames.

The cross-procedure form is [O0213](O0213-cross-procedure-tail-call.md).
The x86-16 selector recognizes an eligible tail call that survives inlining,
stages its arguments and selects a return terminator carrying the target and
argument byte count. The emitter relocates the return address and arguments
and jumps to the target's ordinary entry. Mutual recursion can also run in
constant stack when the inliner turns `A calls B calls A` into a self-call.

## Sample

```basic
SUB CountDown(BYVAL n%)
  IF n% = 0 THEN EXIT SUB
  PRINT n%
  CALL CountDown(n% - 1)      ' tail position
END SUB

CALL CountDown(60000)
```

## Without the optimizer

```asm
CountDown:
    push    bp
    mov     bp, sp
    ...
    mov     ax, [bp+6]
    dec     ax
    push    ax
    call    CountDown        ; a new frame per level -> stack overflow
    mov     sp, bp
    pop     bp
    ret     2
```

## With the optimizer

```asm
CountDown:
    push    bp
    mov     bp, sp
Entry:
    ...
    mov     ax, [bp+6]
    dec     ax
    mov     [bp+6], ax       ; rewrite the parameter slot in place
    jmp     Entry            ; no CALL, no new frame
```

## Equivalent BASIC

```basic
SUB CountDown(BYVAL n%)
  DO
    IF n% = 0 THEN EXIT SUB
    PRINT n%
    n% = n% - 1
  LOOP
END SUB
```

## Why it is safe

The pass declines a call that is not in tail position — anything between it
and the return, or a return of some other value, means the frame is still
needed. It declines a whole function if any alloca's address escapes, because
reusing one frame is only equivalent when no level can still hold a pointer
into the one before it. A function with an armed error handler or inline
assembly is never touched.

## Cross-procedure contract (O0213)

### Requirements

- Must: with optimization enabled, a direct tail call between defined near,
  callee-clean stack procedures on x86-16 reuses the caller's return address
  and returns directly to its caller, including unequal argument byte counts.
- Must: evaluate and stage all outgoing arguments before overwriting any
  incoming argument, saved BP or return address. Copy overlapping argument
  ranges from high addresses to low addresses.
- Must: preserve observable output, return values, caller stack balance and
  the ordinary callee entry (including local initialization). A call with
  work remaining, an escaping frame address, an opaque body, an error handler
  or a NOINLINE target remains a call.
- Should: recognize an empty branch chain ending in a void return,
  as for self recursion. Non-void calls require the matching return in the
  same block.
- Could: extend the same proof to other target ABIs.
- Won't: change external, indirect, far, caller-clean or register conventions
  as part of the near stack ABI implementation; these retain ordinary calls.
  Only void and 16-/32-bit integer results and signatures supported by
  `X86CallAbi.TryDefinitionStackLayout` are eligible. Non-local-jump intrinsics
  and the module entry also retain ordinary calls.

### Observable behavior

- Given a tail call from A to B with different argument widths, when compiled
  with optimization, then B receives the staged values in ABI order and
  returns with the same SP that A would have returned with.
- Given a chain of eligible calls, when the number of transfers exceeds
  available stack frames, then execution still completes in bounded stack.
- Given a call followed by observable work, an incompatible ABI or disabled
  optimization, when selected, then a normal CALL remains.

The x86-16 stack boundary before A's call is BP+4+na, where na is A's
incoming argument size. B's return address is placed at BP+2+na-nb,
where nb is B's outgoing argument size. B's RET nb restores the original
boundary. This uses the existing call ABI rather than an altered signature.

Reference material: [LLVM Language Reference — call instruction](https://llvm.org/docs/LangRef.html#call-instruction)
for tail-position and ABI constraints; [Intel CALL](https://intel.github.io/SDM/instruction/CALL.html)
for near return-address semantics. The implementation is derived from the
repository's stack ABI and this contract, without importing external code.
