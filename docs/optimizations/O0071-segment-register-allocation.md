# O0071 — Segment-register allocation

| | |
|---|---|
| **Status** | 🟡 Partial — call-free machine blocks and string self-append fast paths |
| **Stage** | Emitter |
| **Source** | [MachineEmitter.cs](../../PowerBasic.Compiler/Backend/MachineEmitter.cs), [Assembler.Schedule.cs](../../PowerBasic.Compiler/Asm/Assembler.Schedule.cs), [DosRuntime.Strings.cs](../../PowerBasic.Compiler/Runtime/DosRuntime.Strings.cs) |
| **Tests** | [SegmentRegisterAllocationTests](../../PowerBasic.Compiler.Tests/Backend/SegmentRegisterAllocationTests.cs) |
| **Related** | [O0005](O0005-register-residency.md), [O0015](O0015-udt-zero-cost.md), [R0003](R0003-string-engine.md) |

## The idea

On x86-16 the segment registers are a register class that a modern compiler
never gets to play with. Today ES is reloaded per access to the string/array
heap; keeping it **pinned across a run of statements** removes a `PUSH DS` /
`POP ES` pair (or a `MOV AX,seg` / `MOV ES,AX`) from every one of them.

The same reasoning applies to a mode-13h graphics loop pinning ES to `A000h`,
and to a `DEF SEG`-based `PEEK`/`POKE` run.

## Applies to

```basic
DIM a$, b$, c$
a$ = b$ + c$
a$ = a$ + "x"
a$ = a$ + b$
```

## Without optimization

Each string operation reloads the heap segment before its `REP MOVSB`:

```asm
    mov     ax, [rt_strseg]
    mov     es, ax
    rep     movsb
    mov     ax, [rt_strseg]      ; again
    mov     es, ax
    rep     movsb
```

## Target shape across string statements

```asm
    mov     ax, [rt_strseg]
    mov     es, ax               ; pinned for the whole run
    rep     movsb
    rep     movsb
```

## Equivalent BASIC

Unchanged.

## What it needs

- A liveness model for ES (and optionally DS) across a statement run, with every
  barrier that can change it: a `DEF SEG` statement, a `PEEK`/`POKE`, inline
  asm, a `CALL INTERRUPT`, an external call, a heap compaction inside the string
  runtime, and any `REP` op that sets ES itself.
- Interaction with `ON ERROR`: the handler must not observe a pinned ES that its
  own path did not establish.

## Emitter contract

### Must

- Given two far accesses in the same straight-line machine block, when both
  require the same runtime-owned heap segment and no intervening instruction
  may change ES, DS or the segment cell, then emit the first segment load only.
- Given a segment computed in a general register, reuse ES only while the
  same physical word register still holds that value; writes to any alias of
  that word, including byte and dword writes, end the proof.
- Given a block entry (including ON ERROR/RESUME targets), transfer of control,
  call, inline assembly, explicit segment-register access or unknown effect,
  forget residency. DEF SEG, PEEK/POKE, external calls, interrupts and heap
  compaction are not transparent calls. Do not move a load across a barrier.
- Given a store that could alias a runtime segment cell, reload before the
  next access. Compiler-owned heap accesses and frame cells are disjoint from
  the runtime segment cells. Keep all ES override prefixes and preserve DS.
- The final byte-level scheduler and memory forwarding must not treat a
  segmented access as an ordinary DS/SS access or move it across a segment
  load. With optimization disabled, retain the original instruction stream.

### Should

- In the string self-append fast paths, keep ES on the string heap from the
  byte copy through the block-header update, saving/restoring the caller's ES
  once. Preserve the existing stack layout at all calls and branch targets;
  fallback allocation/compaction remains outside the residency window.
- Apply the same proof to explicit far pointers (including video-memory
  arrays) when their segment source remains unchanged.

### Could / won't

Cross-basic-block dataflow and changing the public string runtime ABI are
outside this conservative tier. No assumptions about the incoming ES at a
function or runtime call boundary are permitted. Hand-written graphics and
DEF SEG runtime calls retain their own segment setup.

Reference: Intel 8086 Family User's Manual (October 1979), segment registers,
MOV and string instructions. This is an original implementation based on the
existing machine operand/effect model, not a port of external code.

## Implemented

In the optimized x86-16 emitter, two accesses to the array heap within a
machine block now need only one setup:

```asm
    mov     es, [rt_arrseg]
    mov     ax, es:[si]
    mov     es:[si+2], ax
    mov     dx, es:[si+4]
```

The same rule applies to far addresses with a segment held in an unchanged
general register. With optimization disabled, each access still emits its
own segment load. The literal and variable string self-append routines also
hold ES between copying the bytes and updating the heap block header;
caller ES is saved and restored once on those paths.

## Still planned

- Pin the string heap across separate BASIC string runtime calls. The runtime
  currently saves/restores ES at its public entries. A dedicated internal
  calling convention and an error-exit restoration proof are needed before
  those calls may share a residency window; the existing ABI is unchanged.
- Extend residency to hand-written graphics and DEF SEG runtime loops where
  the required segment can be proved across their internal control flow.
- Verify byte-identical observable output against the genuine dialect oracles
  in both optimizer modes. The regression fixture also compares both builds
  through the in-tree 8086 execution model.

## Internal string-call residency

Given an optimized standalone image with no ON ERROR, TRY or inline assembly,
when two or more consecutive string-kernel calls in one machine block are
separated only by safe register or compiler-owned cell staging, save ES once,
load the string heap once, call private resident entries and restore ES after
the last call. A single call, opaque memory access, stack-pointer operation,
other call, control transfer or block boundary ends the run. The ordinary
runtime entry points remain available and preserve their original ABI.

The private entries take ES = rt_strseg, leave ES unchanged on normal return,
and use resident allocation/free/copy helpers. Compaction reestablishes ES
before continuing. Error-handling programs deliberately retain the public
entries: a nonlocal rt_raise would otherwise skip the caller's saved ES.
The allocator must not insert a stack save across code that reads SP, and the
runtime trimmer must retain the private section only when referenced.

## Packed-video and DEF SEG runs

The same call-run allocator may pin ES to A000h for the already-certified
packed pixel writer and PEEK/POKE whose DEF SEG and in-aperture offsets are
proved by the existing default-segment analysis. Unknown or arbitrary
segments are barriers: POKE can otherwise overwrite rt_defseg itself or a
saved stack word. A single access retains its ordinary ABI entry; every
resident access preserves its volatile memory operation and order.
