# O0103 — Shared epilogue for multiple exits

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | x86 back end (emission) |
| **Source** | `Backend/MachineEmitter.cs` |
| **Verifying tests** | `Backend/BackendSharedEpilogueTests.cs`, `Backend/BackendStringLifetimeTests.cs`, `Backend/BackendCrossProcedureTailCallTests.cs` |
| **Related** | [O0095](O0095-branch-tail-merging.md), [O0102](O0102-return-value-forwarding.md), [O0070](O0070-leaf-frame-elision.md), [O0230](O0230-jump-to-next-removal.md) |

## The idea

A procedure with several `EXIT SUB`/`EXIT FUNCTION` points can route its
ordinary returns through one stack teardown. The exit whose teardown is
already adjacent to its body falls straight into it.

```basic
SUB Process(BYVAL k%)
  IF k% < 0 THEN EXIT SUB
  IF k% = 0 THEN EXIT SUB
  PRINT k%
END SUB
```

```asm
    cmp     ax, 0000h
    jl      Epilogue
    je      Epilogue
    ...                      ; PRINT k%
Epilogue:
    mov     sp, bp
    pop     bp
    ret     2
```

## Requirements

- **Must** share only the ordinary x86-16 ABI teardown, after selection,
  register allocation and the final frame-elision decision. Every exit keeps
  its own result-register preparation and owned-string/FLEX cleanup.
- **Must** preserve callee cleanup bytes, caller-clean conventions, BP and SP,
  and all result registers. Tail transfers and module-exit callbacks keep their
  existing emission. With optimization off, keep all original teardowns.
- **Must** use a procedure-local label at the last ordinary return for a
  profitable shared framed teardown. Other ordinary exits jump directly to
  it, and the anchor emits the teardown without a jump or block reordering.
- **Must** compare encoding costs: a framed teardown is 4 or 6 bytes, a
  frameless return is 1 or 3 bytes, a near jump is 3 bytes and a short jump
  is 2. Prefer duplication on equal cost. For a frameless RET n, a previous
  return within short-jump range can save a byte; otherwise keep a local RET n.
- **Should** keep small (at most four bytes) teardowns local under SPEED on
  prefetch-bound 8086–286 targets, avoiding a taken jump for a marginal size
  saving. Larger teardowns remain shared.
- **Could** combine earlier cleanup sequences through general tail merging.
- **Won't** move blocks, share across procedures, or merge arbitrary cleanup
  instructions as part of this pass.

## Observable behaviour

- Given several framed exits, when optimized, then only the last ordinary
  exit emits the full teardown and earlier exits jump to that exact location.
- Given a single exit, a one-byte RET or an unprofitable jump, then the
  original local return remains. Given optimization disabled, all exits keep
  their original teardown.
- Given an early or final return, then the caller observes the same return
  value, restored BP/SP and output as without optimization; owned resources
  are released on each path before reaching the teardown.
- Given a tail transfer or a module-exit callback, then its distinct exit
  semantics are unchanged.

## Reference

The byte costs are the x86 near/short JMP and RET encodings (Intel 8086 Family
User's Manual, instruction set reference). GCC documents the general
tail-merging/cross-jumping transformation in its
[optimization options](https://gcc.gnu.org/onlinedocs/gcc/Optimize-Options.html).
This pass is an independent implementation using the existing assembler and ABI,
not a port of external code.
