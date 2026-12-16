# O0010 — Redundant-statement elimination / `DEF SEG` coalescing

| | |
|---|---|
| **Status** | ✅ Implemented — local `DEF SEG` coalescing across proven segment-transparent calls |
| **Stage** | IR memory optimization (`DeadStoreElim`) |
| **Source** | `Ir/IrLowering.cs` (`DEF SEG` is a store to the runtime's `rt_defseg` cell); `Ir/Passes/DeadStoreElim.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Ir/DefSegCoalescingTests.cs`; `tests/diff/DEFSEG.BAS` with its sidecar `DEFSEG.diff` (`scripts/run-diff-tests.sh`) |
| **Gate** | `--optimize` |
| **Related** | [O0002](O0002-dead-code-elimination.md), [O0016](O0016-value-fact-analysis.md), [O0020](O0020-idiom-replacement.md) |
| **Split into** | [O0211](O0211-console-setter-elimination.md) |

## What it is

A statement whose effect nothing can observe is not emitted.

**This page covers `DEF SEG` coalescing.** `DEF SEG` sets the segment base that
`PEEK`/`POKE`/`BLOAD`/`BSAVE`/`CALL ABSOLUTE` use: when the window from one
`DEF SEG` to the next contains only statements that are provably
**segment-transparent**, the first one changes nothing anyone reads, and it
drops.

Redundant console-state setters collapse by the same argument and are the
separate entry [O0211](O0211-console-setter-elimination.md).

On the IR, `DEF SEG = n` is a store to the runtime's `rt_defseg` cell, so the
coalescing is dead-store elimination. A full overwrite in the same basic block
kills an earlier store if no intervening instruction can observe it. Exact BASIC
runtime declarations for literal/numeric console `PRINT` (including newline and
comma) and `LOCATE` are segment-transparent, even though they have observable
I/O and may access other memory. A literal print must read a known, disjoint
constant byte buffer; an arbitrary pointer is not a proof.

## Requirements

- **Must:** remove the earlier segment store across the documented sample;
  preserve the later store, all calls and evaluation of both operands.
- **Must:** retain stores across segment reads, unknown or indirect calls,
  incompatible runtime signatures, inline assembly and basic-block boundaries.
  Functions with hidden error flow or inline assembly remain excluded by the
  existing pipeline. Bare `DEF SEG` is a runtime reset and remains a barrier.
- **Must:** keep ordinary memory DSE conservative across these I/O calls.
- **Should:** cover numeric output and the console separator routines with the
  same exact ABI proof.
- **Could:** extend the proven set as other runtime contracts are established.
- **Won't:** infer transparency from a runtime-name prefix, erase I/O, or change
  console-setter elimination (O0211).

Given two segment stores separated only by proven transparent instructions,
when DSE runs, then only the last store remains and output is unchanged.
Given an observer or opaque boundary, when DSE runs, then both stores remain.
Given a store to unrelated memory across a console call, when DSE runs, then
its existing call barrier remains in force.

References: [Microsoft QuickBASIC 4.5 language reference](https://pcjs.jdmulloy.com/documents/books/mspl13/basic/qblang/)
for the segment consumers; [LLVM alias analysis documentation](https://llvm.org/docs/AliasAnalysis.html)
for location-specific mod/ref reasoning. The implementation is original and uses
the repository's runtime ABI and pointer identities, not external code.

## Sample

```basic
DEF SEG = &HB800          ' (1) nothing between here and (2) touches the segment
PRINT "hello"
LOCATE 2, 1
DEF SEG = &HA000          ' (2)
POKE 0, 15
```

## Without the optimizer

```asm
    mov     ax, 0B800h
    mov     [rt_defseg], ax    ; (1) stored, never read
    ...                        ; PRINT / LOCATE
    mov     ax, 0A000h
    mov     [rt_defseg], ax    ; (2)
    ...                        ; POKE
```

## With the optimizer

```asm
    ...                        ; PRINT / LOCATE
    mov     ax, 0A000h
    mov     [rt_defseg], ax
    ...                        ; POKE
```

## Equivalent BASIC

```basic
PRINT "hello"
LOCATE 2, 1
DEF SEG = &HA000
POKE 0, 15
```

## Why it is safe

The window scan is conservative on purpose. Any of the following **ends** it and
keeps the `DEF SEG`:

- a `PEEK`-family expression or a `POKE`/`BLOAD`/`BSAVE`/interrupt statement;
- inline assembly (it may read `rt_defseg` directly);
- a user procedure call (the callee may `PEEK`);
- any control flow — a branch could arrive with a different segment in effect.

## Verification

The IR tests assert the surviving segment word, unchanged console calls and
observer barriers. The execution test compares stdout, screen and cursor with
optimization enabled and disabled. The differential probe writes a known byte
in text video memory and reads it back after the coalescing window; both direct
optimizer modes are compared byte-for-byte against each available dialect
oracle. The differential harness also exercises its existing PB35 round-trip
lane. Oracle availability and CI results determine which runs are verified.

## Limits

Two further shapes from the original design are elsewhere or still open:

- **empty loops** collapsing to their counter end value is implemented as an
  idiom, [O0020](O0020-idiom-replacement.md);
- **bounds-check deduplication and hoisting** (as opposed to *removal*, which
  [O0016](O0016-value-fact-analysis.md) does when the check provably cannot
  fire) is roadmap: a check that *can* fail is observable behavior (Error 9), so
  it may only be deduplicated or hoisted, never dropped.
