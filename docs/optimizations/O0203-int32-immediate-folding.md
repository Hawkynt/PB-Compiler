# O0203 — 32-bit immediate operand folding

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | x86 back end (instruction selection) |
| **Source** | `Backend/InstructionSelector.cs` — `SelectWideBinary`, `SelectWideCmpValue`, `TryOperandPair`, `EmitWideZeroCompareFlags` |
| **Gate** | `--optimize` |
| **Verified by** | `tests/diff/DIFF47.BAS`, `O0203ImmediateFoldingTests`, `BackendWideCompareTests` |
| **Split from** | [O0008](O0008-peephole-zero-idiom.md) |

## What it is

The LONG/DWORD path folds a constant the same way as the 16-bit one, into
immediate **pair** operations:

- `AND`/`OR`/`XOR` on the low word in AX and the high word in DX;
- `ADD AX,imm` + `ADC DX,imm` (and `SUB`/`SBB`);
- comparisons as a high-word `CMP` against the constant's high half, then a
  low-word `CMP` against its low half.

`TryOperandPair` splits the constant into its two immediate halves. With
optimization enabled, equality and inequality against a literal zero (on either
side) use the zero flag from ORing the two words into a scratch register. A
branch-only comparison consumes those flags directly; a value comparison
materializes BASIC's -1/0 truth value. An already native dword uses a single
native CMP instead. Nonzero constants and ordering comparisons retain their
normal comparison sequence.

## Requirements

- Must: preserve both input halves, signed and unsigned equality, inequality,
  BASIC truth values, and branch destinations; gate the new zero idiom on optimization.
- Should: avoid a redundant compare or boolean materialization for a branch-only test.
- Could: coalesce the scratch copy during allocation when safe.
- Won't: change arithmetic carry chains, ordering semantics, or native register policy.

Given a runtime LONG/DWORD with both halves zero, only one half zero, or both
nonzero, when compared with zero, then equality is true exactly when both
halves are zero and inequality is its complement. Given a later use of the
original value, the comparison must not alter it. Given optimization disabled
or a nonzero/ordered comparison, the pair-CMP path remains available.

## Sample

```basic
DIM p&, t&
t& = p& + 100
IF p& = 0 THEN PRINT "null"
```

## Without / with

```asm
    ; without: load the constant into CX:BX, push/pop the pair, then add
    mov     ax, [p]
    mov     dx, [p+2]
    add     ax, 0064h        ; with
    adc     dx, 0000h
    ...
    mov     ax, [p]          ; the zero test
    or      ax, [p+2]
    jnz     NotNull
```

## Why it is safe

The OR result is zero exactly when both words are zero. Only ZF is used
for this equality/inequality test; the scratch destination preserves the input.
See the [Intel instruction-set reference](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html),
volume 2, OR and Jcc. No external implementation code is reused.

Each half is combined with the corresponding half of the constant, and the carry
chain (`ADC`/`SBB`) reproduces the 32-bit arithmetic exactly. The
`$ERROR OVERFLOW` trap is an explicit sign test added by the IR lowering, so it
does not depend on the flags of the high-half operation.
