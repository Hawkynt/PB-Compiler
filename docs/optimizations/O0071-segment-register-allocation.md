# O0071 — Segment-register allocation

| | |
|---|---|
| **Status** | ✅ Implemented — local ES residency and certified runtime call runs |
| **Stage** | Emitter |
| **Source** | [MachineEmitter.cs](../../PowerBasic.Compiler/Backend/MachineEmitter.cs), [Assembler.Schedule.cs](../../PowerBasic.Compiler/Asm/Assembler.Schedule.cs), [DosRuntime.Strings.cs](../../PowerBasic.Compiler/Runtime/DosRuntime.Strings.cs), [DosRuntime.LowLevel.cs](../../PowerBasic.Compiler/Runtime/DosRuntime.LowLevel.cs), [IrDefaultSegmentAnalysis.cs](../../PowerBasic.Compiler/Ir/Analysis/IrDefaultSegmentAnalysis.cs) |
| **Tests** | [SegmentRegisterAllocationTests](../../PowerBasic.Compiler.Tests/Backend/SegmentRegisterAllocationTests.cs), [SEGALLOC.BAS](../../tests/diff/SEGALLOC.BAS) |
| **Related** | [O0005](O0005-register-residency.md), [O0015](O0015-udt-zero-cost.md), [R0003](R0003-string-engine.md) |

## The idea

On x86-16 the segment registers are a register class that a modern compiler
never gets to play with. Without optimization ES is reloaded per access to the string/array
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

## With optimization across string statements

```asm
    push    es
    mov     es, [rt_strseg]
    call    rt_strcat_resident
    ; stage the next arguments
    call    rt_strcatlit_resident
    ; stage the next arguments
    call    rt_strcatvar_resident
    pop     es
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
  unknown call, inline assembly, explicit segment-register access or unknown effect,
  forget residency. DEF SEG, uncertified PEEK/POKE, external calls, interrupts and heap
  compaction are barriers. Only certified private runtime entries preserve a call-run fact. Do not move a load across a barrier.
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
  fallback allocation either uses the ordinary ABI or the certified private helpers; compaction reestablishes ES.
- Apply the same proof to explicit far pointers (including video-memory
  arrays) when their segment source remains unchanged.

### Could / won't

Cross-basic-block dataflow and changing the public string runtime ABI are
outside this conservative tier. No assumptions about the incoming ES at a
function or runtime call boundary are permitted. Uncertified graphics and
DEF SEG runtime calls retain their own segment setup.

Reference: Intel 8086 Family User's Manual (October 1979), segment registers,
MOV and string instructions. This is an original implementation based on the
existing machine operand/effect model, not a port of external code.

## Implemented

In the optimized x86-16 emitter, two accesses to the same heap or the same
dynamic array within a machine block need only one setup:

```asm
    mov     es, [bp-4]          ; the array's segment (#954)
    mov     ax, es:[si]
    mov     es:[si+2], ax
    mov     dx, es:[si+4]
```

The same rule applies to far addresses with a segment held in an unchanged
general register. With optimization disabled, each access still emits its
own segment load.

A dynamic array's segment is an ordinary value that the allocator may spill.
Its reload goes straight from the frame or data cell into ES
(`SegmentReloadFolding`), without a general register, and is left out while ES
still holds that cell. A write that may reach the cell, a call or a block
boundary ends that knowledge.

The literal and variable string self-append routines also
hold ES between copying the bytes and updating the heap block header;
caller ES is saved and restored once on those paths.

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

## Validation

The NUnit fixture checks exact segment-load counts, retained overrides,
register aliases, heap switches, call and block barriers, private string
helper references, video call runs and both optimizer settings across the
advertised dialects. The PB35/PB36 differential fixture writes a result file
for the existing genuine compiler harness. Run the full dialect-oracle
matrix before merging; implementation status does not assert that every
external toolchain was available or executed.
