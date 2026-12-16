# O0240 — `REP STOSD` constant loop fill

| | |
|---|---|
| **Status** | ✅ Implemented on the IR path |
| **Stage** | IR middle end / DOS runtime |
| **Source** | `Ir/Passes/LibraryCallRecognition.WordFill.cs`, `Backend/RuntimeAbi.cs`, `Runtime/DosRuntime.Memory.cs` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` + `$CPU 80386` or later |
| **Verified by** | `PowerBasic.Compiler.Tests/Backend/O0240ConstantLoopFillTests.cs`, `O0227WordFillRecognitionTests`, `tests/diff/DIFF75.BAS`, `tests/diff/**/WORDFILL.BAS` |
| **Split from** | [C0001](C0001-386-codegen.md) |
| **Requires** | [O0227](O0227-constant-fill-stosw.md) |

## What it is

A proven constant word fill recognized by O0227 is widened on 386+ DOS
targets. It uses a segmented runtime kernel, not a byte-pattern memset.
For a word with unsigned bit pattern `w`, EAX holds `w | (w << 16)`;
the repeat count is the number of word pairs, not bytes or elements.

## Requirements

- **Must:** Given an optimized SPEED build on 386+ and an eligible contiguous
  constant INTEGER fill, when the loop executes, then the word-fill kernel
  uses `REP STOSD` for exactly floor(count/2) pairs and a single `STOSW`
  for an odd count, preserving all 16 bits of the pattern.
- **Must:** Given even or odd counts and positive, negative, or zero word
  patterns, then every element, adjacent sentinel, and the final FOR counter
  agree with the scalar loop.
- **Must:** Given an 8086/286 target, then the existing word kernel remains
  free of 386 instructions. Given disabled optimization or a non-SPEED
  objective, then no word-fill loop replacement is introduced.
- **Must:** Retain O0227's proof of in-bounds contiguous writes, finite
  unit-stride iteration and absence of additional observable effects.
- **Should:** Verify the kernel bytes specifically, not the entire executable
  (the startup BSS clear can independently contain `REP STOSD`).
- **Could:** Test local stack arrays as well as static arrays.
- **Won't:** Widen dynamic, absolute, or otherwise unproven storage, add
  hosted-target runtime dependencies, or change the source-level loop semantics.

## Sample

```basic
$CPU 80386
$OPTIMIZE SPEED
DIM a%(0 TO 999), i%
FOR i% = 0 TO 999
  a%(i%) = 7
NEXT
```

## With the optimizer

The call passes BX:DI (destination segment:offset), AX (word pattern), and
CX (word count). The kernel broadcasts the pattern into EAX, clears DF,
halves CX, issues `REP STOSD` and stores a final AX word if needed. ES is
restored on return. The 16-bit address size deliberately uses CX and DI
even though the store operand is 32 bits.

## Why it is safe

The little-endian dword store is byte-identical to two word stores of the
same value, and the odd tail never writes past the proven extent. O0227
preserves the final counter and declines unsafe loop shapes. No external
implementation is incorporated.

Reference: [Intel instruction-set reference, STOS](https://intel.github.io/SDM/instruction/STOS-STOSB-STOSW-STOSD-STOSQ.html).
