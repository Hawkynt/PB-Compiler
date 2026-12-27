# O0035 — Jump relaxation and threading

| | |
|---|---|
| **Status** | ✅ Implemented (short-form relaxation on every optimized image; jump-to-next removal) |
| **Stage** | Assembler |
| **Source** | `Asm/Assembler.cs` (branch fixups), `Asm/Assembler.JumpRelaxation.cs` (the sweep), `Asm/Assembler.Peephole.cs` (cuts) |
| **Verified by** | `JumpRelaxationTests` |
| **Gate** | `--optimize` (was `$OPTIMIZE SIZE` only) |
| **Related** | [O0008](O0008-peephole-zero-idiom.md), [O0041](O0041-branch-layout.md), [P0006](P0006-header-squeeze.md) |
| **Split into** | [O0230](O0230-jump-to-next-removal.md) |

## What it is

A forward branch is emitted in the near form only because its target was still
unbound when the instruction was written. Once the target is known and the
displacement fits a signed byte, the branch is rewritten to the 2-byte **short**
form — smaller and easier on the 8086's 4-byte prefetch queue.

This matters for more than size: the near conditional form `0F 8x rel16` is an
**80386** encoding. On the 8086 this compiler targets, that `0F` byte is
`POP CS`.

Removing a jump whose target is the next instruction is the separate entry
[O0230](O0230-jump-to-next-removal.md).

## Sample

```basic
DIM x%
IF x% = 0 THEN
  PRINT "zero"
END IF
PRINT "done"
```

## Without the optimizer

```asm
    mov     ax, [x]
    or      ax, ax
    db      0Fh, 85h         ; jne near EndIf  (386 encoding!)
    dw      offset EndIf
    ...                      ; PRINT "zero"
    jmp     EndIf            ; to the very next instruction
EndIf:
    ...                      ; PRINT "done"
```

## With the optimizer

```asm
    mov     ax, [x]
    or      ax, ax
    jne     EndIf            ; 75 xx — two bytes, 8086-legal
    ...                      ; PRINT "zero"
EndIf:
    ...                      ; PRINT "done"
```

## Equivalent BASIC

Unchanged — pure encoding.

## Why it is safe

Relaxation only rewrites a branch whose resolved displacement provably fits the
short form, and the removal only applies to a jump whose target is the
immediately following instruction, so control flow is identical in both cases.
Everything downstream is re-laid-out consistently because the assembler owns
every label and fixup.

## Compile time

Relaxation runs in sweeps until nothing more shrinks. A sweep decides each jump
against the positions the earlier cuts of that sweep left, reading them from a
running total of the bytes cut below each position, and applies all of its cuts
in one pass over the labels, fixups and records at the end. Cutting each jump at
once rescanned all of them per cut, which made the pass quadratic: 1000 IFs in
one unoptimized program spent 13 of 20 seconds there. The result is the same as
cutting one jump at a time; `JumpRelaxationTests` compares the two on random
jump streams, and a sweep that meets a layout it cannot prove equivalent hands
over to the one-cut-at-a-time loop.
