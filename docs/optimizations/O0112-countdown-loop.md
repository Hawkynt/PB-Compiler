# O0112 — Countdown loop with `DEC`/`JNZ`

| | |
|---|---|
| **Status** | ✅ Implemented — proven fixed-trip signed INTEGER countdown in optimized x86 selection |
| **Stage** | x86 instruction selection |
| **Verified by** | [`CountdownLoopTests`](../../PowerBasic.Compiler.Tests/Backend/CountdownLoopTests.cs), [`COUNTDOWN.BAS`](../../tests/diff/COUNTDOWN.BAS) via `scripts/run-diff-tests.sh` |
| **Source** | [`InstructionSelector.Countdown.cs`](../../PowerBasic.Compiler/Backend/InstructionSelector.Countdown.cs) and [`InstructionSelector.cs`](../../PowerBasic.Compiler/Backend/InstructionSelector.cs) |
| **Related** | [O0005](O0005-register-residency.md), [O0111](O0111-redundant-induction-variables.md), [O0113](O0113-loop-bounds-hoisted.md) |

## The idea

A fixed-trip loop whose counter value is not observed inside the body can count
**down to zero** instead of up to a limit: the decrement sets ZF itself, so the
compare disappears and the loop control becomes two instructions.

## Applies to

```basic
$OPTIMIZE SPEED
DIM i%, s%
FOR i% = 1 TO 100
  s% = s% + 7                ' i% is not read
NEXT
```

## Before

```asm
    mov     si, 0001h
Top:
    cmp     si, 0064h        ; compare against the limit
    jg      Done
    add     di, 0007h
    inc     si
    jmp     Top
Done:
    mov     [i], si
```

## After

```asm
    mov     cx, 0064h
Top:
    add     di, 0007h
    dec     cx               ; sets ZF
    jnz     Top
    mov     word ptr [i], 0065h   ; the observable end value, stored once
```

Four instructions per iteration become three, and one of them is no longer a
compare.

## Requirements (O0112)

- Must: an optimized x86 INTEGER loop with a proven positive fixed trip count, a single entry and
  normal exit, and no observation of its counter during the loop uses a word countdown and a
  bottom DEC/JNZ instead of an upper/lower-bound comparison. Other loop-carried values are unchanged.
- Must: preserve the counter's original increment-then-test value (QUIRK 2.28) on normal exit if used.
- Must: decline loops that can wrap, have runtime bounds or STEP, read or write the counter in the
  body (including through an array index or by reference), carry a stepped element pointer,
  or have an early exit or opaque assembly.
  Zero-trip loops must still execute zero times; the ordinary path may fold their entry test.
- Should: apply to ascending and descending constant STEP, including steps greater than one in
  magnitude, for every native x86 dialect with optimization enabled.
- Could: extend to other counter widths and more complex control flow later.
- Won't: introduce runtime trip-count arithmetic or change the faithful path.

## Behaviour

Given a canonical signed 16-bit SSA induction recurrence and a constant bound, when scalar
evolution proves a positive trip count and the mathematical final value remains in INTEGER range,
then selection initializes the hidden countdown with that count. At the latch, DEC sets ZF and
JNZ returns to the body; no separate compare is needed. The ordinary counter value is restored
on the dedicated exit when live. The counter need not occupy a particular physical register.

Given an observed counter, a stepped element pointer, an ambiguous entry/exit, a zero or unknown trip count, or a final
value outside INTEGER range, when selecting the loop, then the ordinary compare path remains.
A stepped element pointer can hide the original subscript use from SSA; keep the existing
address-induction selection and register allocation for that loop.
For example, 1 TO 32767 STEP 1 can wrap and run forever, and must not be made finite.

Given an ascending, descending or zero-trip BASIC loop, when optimized and faithful images run,
then their observable output (including the counter after NEXT) must be byte-identical.
The tests also check machine instructions rather than assuming a particular allocated register.

Instruction semantics: Intel 64 and IA-32 Architectures Software Developer's Manual, volume 2,
DEC and Jcc (JNZ/JNE tests ZF=0). This is an independent selection rewrite using existing IR facts,
not imported implementation code.
