# O0095 — Common branch-tail merging

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Source** | `Asm/Assembler.BranchTailMerge.cs`, `Backend/MachineEmitter.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Asm/BranchTailMergeTests.cs` |
| **Gate** | `--optimize` + `$OPTIMIZE SIZE`, standalone x86-16 |
| **Stage** | Assembler |
| **Related** | [O0040](O0040-identical-code-folding.md), [O0103](O0103-shared-epilogue.md), [P0006](P0006-header-squeeze.md) |

## The idea

Identical **suffixes** of `THEN`, `ELSE` or `SELECT CASE` arms need to exist
once. Each arm branches into the shared tail instead of carrying its own copy.

[O0040](O0040-identical-code-folding.md) folds whole identical *procedure*
regions; this is the same congruence test applied to the tails of sibling
blocks, which is where duplicated code most often appears in generated output.

## Applies to

```basic
SELECT CASE k%
  CASE 1 : v% = 10 : PRINT v% : CALL Cleanup
  CASE 2 : v% = 20 : PRINT v% : CALL Cleanup
  CASE 3 : v% = 30 : PRINT v% : CALL Cleanup
END SELECT
```

## Before merging

Each arm emits its own `PRINT v%` and `CALL Cleanup`.

## After merging

```asm
Arm1:
    mov     word ptr [v], 000Ah
    jmp     Tail
Arm2:
    mov     word ptr [v], 0014h
    jmp     Tail
Arm3:
    mov     word ptr [v], 001Eh
Tail:
    ...                      ; PRINT v% : CALL Cleanup, once
```

## Equivalent BASIC

```basic
SELECT CASE k%
  CASE 1 : v% = 10
  CASE 2 : v% = 20
  CASE 3 : v% = 30
END SELECT
PRINT v% : CALL Cleanup
```

## Design

- The same byte-plus-fixup congruence principle
  [O0040](O0040-identical-code-folding.md) uses, applied backwards from each
  arm's end until the sequences diverge.
- A size-versus-speed judgement: merging can add a taken jump per arm, so on a
  fetch-bound target it wins on size and can lose on time
  ([O0174](O0174-target-cost-models.md)). Natural fit for `$OPTIMIZE SIZE`.

## Acceptance contract

- **Must:** with optimization for size enabled, compare the emitted suffixes of
  blocks with the same continuation (explicit direct jump or layout fallthrough).
  Compare backwards at recorded machine-instruction boundaries, including the
  kind, relative position, target identity and addend of every fixup.
- **Must:** redirect a duplicate to the surviving suffix only when the replacement
  near jump saves bytes. Preserve block entries, flags, stack and memory effects;
  reject interior labels, ambiguous address references and segment relocations.
- **Must:** leave the faithful and speed-only paths unchanged; skip functions
  containing inline assembly or address-taken error-resume blocks.
- **Should:** share one surviving suffix across multiple CASE arms, including an
  arm whose continuation is reached by fallthrough.
- **Could:** consider short-jump savings in a future cost model.
- **Won't:** move arbitrary machine code, guess x86 instruction boundaries,
  or introduce a profile-based speed policy (O0399).

Given two arms with distinct prefixes and identical suffixes and a common
continuation, when assembled for size, then each prefix still runs and both
paths enter one copy of the suffix. Given differing fixups, entry points,
continuations, a non-profitable suffix or a disabled gate, then retain the
original paths.

Reference: [GCC tail merging](https://gcc.gnu.org/onlinedocs/gcc-15.2.0/gcc/Optimize-Options.html)
and [LLVM branch folding](https://llvm.org/docs/doxygen/BranchFolding_8cpp.html)
describe the general cross-jumping transformation and size trade-off. The
implementation is original and uses the assembler's own fixup and offset
bookkeeping; no upstream implementation code is imported.

The emitter records boundaries after physical register allocation, and the assembler
compares the corresponding emitted instruction groups before its peephole and
jump relaxation. A fallthrough is preferred as the survivor. Removed bytes are
accounted for through the existing shrink operation; the replacement near jump
has an ordinary relative fixup and may subsequently relax to short form.
Only matching external label identities are accepted, a conservative subset of
O0040's normalized internal-target comparison.
