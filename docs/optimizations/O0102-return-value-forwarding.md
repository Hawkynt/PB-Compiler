# O0102 — Return-value forwarding

| | |
|---|---|
| **Status** | ✅ Implemented (promotable numeric and owned dynamic-string results) |
| **Stage** | IR middle end + x86 back end (instruction selection) |
| **Source** | `Ir/IrLowering.cs` — `ReturnFromFunction`; `Ir/Passes/Mem2Reg.cs`; `Backend/InstructionSelector.cs` — `SelectRet` |
| **Tests** | `Ir/ReturnValueForwardingTests.cs`; `Ir/StringResultBufferForwardingTests.cs`; `Backend/BackendStringLifetimeTests.cs` (compiler tests) |
| **Related** | [O0006](O0006-inlining.md), [O0027](O0027-copy-propagation.md), [O0070](O0070-leaf-frame-elision.md), [O0295](O0295-string-result-buffer-forwarding.md) |

## The idea

A `FUNCTION`'s result is written to the result slot (the pseudo-variable named
like the function) and loaded again by the epilogue. When the final assignment
to the result is the last statement on its path, the expression should be
computed **directly into the return register**, and the slot never written.

## Applies to

```basic
FUNCTION Scale%(BYVAL v%)
  LOCAL t%
  t% = v% * 3
  Scale% = t% + 1
END FUNCTION
```

## Without slot promotion

```asm
    mov     ax, [bp-2]       ; t%
    inc     ax
    mov     [bp-4], ax       ; the result slot
    ...
    mov     ax, [bp-4]       ; epilogue reload
    mov     sp, bp
    pop     bp
    ret     2
```

## With slot promotion

```asm
    mov     ax, [bp-2]
    inc     ax               ; already in the return register
    mov     sp, bp
    pop     bp
    ret     2
```

## Now

The lowering gives the result pseudo-variable an ordinary alloca and ends every
exit (`EXIT FUNCTION`/`EXIT DEF` included, via `ReturnFromFunction`) with a load
of it followed by `ret`. `Mem2Reg` promotes that alloca when
every use is a direct, same-width load or store, so each `ret` names the SSA value
the last assignment on its path produced (a phi where paths join), and the slot
store and reload disappear. `SelectRet` then moves that value straight into the
return channel: `AX` for a word or byte, `DX:AX` for a `LONG`, an `FLD` onto the
x87 stack for SINGLE/DOUBLE. Multi-exit functions need no special case because
each exit is its own `ret`.

MBF results (BASICA/GW floats) are never promoted: `Mem2Reg.IsPromotable` refuses
an MBF cell, so they keep the slot and the conversion on return.

## Dynamic-string results

A dynamic STRING result is an owned runtime handle (`ptr`), returned in AX.
The result pseudo-variable owns its current handle until the function returns.
An assignment evaluates the new value before releasing the old one; reading a
string variable produces an owned copy unless a proven ownership move applies.
`ReturnFromFunction` releases other owned local and BYVAL strings but excludes
the result cell, transferring its current handle to the caller exactly once.
An unassigned result is the null (empty) handle. The caller adopts or consumes
that handle without a second copy, and frees discarded results (see O0295).

Given a private result cell, when `Mem2Reg` promotes it, then each return uses
the reaching owned handle directly, including a phi at a control-flow join.
Given an early exit, when the result is unassigned or has been overwritten,
then the exit returns the current handle, not a stale or freed one. If the
result address escapes or its storage is not promotable, retain the cell.
Promotion does not eliminate required ownership calls; the selected return
must keep the live handle across any cleanup calls before placing it in AX.

### Scope (MoSCoW)

- Must: eliminate private result cells for numeric and dynamic-string results,
  preserve ownership, last-assignment semantics and empty results on all exits.
- Should: verify the IR and execute both optimizer modes with distinct paths,
  replacement and local cleanup.
- Could: coalesce the final register move when allocation permits it.
- Won't: change the string ABI, force promotion of escaping cells, or promote
  MBF storage. Machine spills remain legal.

Reference: [LLVM mem2reg](https://llvm.org/docs/Passes.html#mem2reg-promote-memory-to-register)
for the general SSA promotion principle; the implementation is the existing
PB IR and ownership model, with no imported implementation code.
