# C0002 — `$CPU 80486` gate

| | |
|---|---|
| **Status** | ✅ Implemented — byte-reversal selection, inline exchange instructions and alignment; full oracle verification pending |
| **Stage** | x86-16 back end (emission) |
| **Verified by** | `C0002Cpu486Tests` (selection, CPU floor, encodings, operand effects, execution); `LoopAlignmentTests.Compile_GivenLoopWithCpu586AndSpeed_ThenLoopTopNopPadded`; `OptimizerTests` (C2) |
| **Source** | `Backend/InstructionSelector.ByteSwap.cs`, `Backend/MachineEmitter.cs`, `Asm/Assembler.Instructions.cs`, `Asm/TextAssembler.cs`, `Asm/TextAssembler.Effects.cs`, `CodeGen/CodeGenerator.InlineAsmTargeting.cs`; `CodeGen/CodeGenerator.Backend.cs` — `EmitBackendFunction` (procedure entry) |
| **Gate** | `$CPU 80486` / `-G486` (`LanguageFeature.Cpu486`); loop alignment additionally needs `$OPTIMIZE SPEED` |
| **Related** | [C0001](C0001-386-codegen.md), [O0041](O0041-branch-layout.md), [R0004](R0004-asm-intrinsics.md) |

## Requirements

- **Must:** an optimized 486-or-later x86-16 selection of a pure 32-bit byte-reversal expression
  may replace its masks, logical shifts and ORs with one `BSWAP r32`. All 32 output bits
  must be accounted for, from one SSA source, in reverse byte order; intermediates with
  other users must not disappear. No 486 opcode may be introduced below that CPU floor
  or by this optimization with optimization disabled.
- **Must:** binary-record conversions (`MKL$`, `CVL`, etc.) remain little-endian, as documented
  in [X86-BACKEND.md](../X86-BACKEND.md). Their round trip is an identity, not a byte swap.
  Only actual endian reversal (e.g. converting network-order records or graphics masks) qualifies.
- **Must:** preserve the existing 16-byte procedure-entry and hot-loop alignment gates and
  output semantics. Procedure padding is skipped by CALL; loop padding runs only on entry,
  not on a back-edge.
- **Must:** expose `XADD` and `CMPXCHG` to inline assembly on 486-or-later targets, with the
  architectural operand widths and flag/register effects; reject unsupported target forms
  rather than silently emit an instruction below its CPU floor.
- **Should:** continue opportunistic selection of simple instructions over microcoded
  equivalents where already supported.
- **Could:** extend byte-permutation recognition to additional equivalent idioms later.
- **Won't:** change binary string formats, add BASIC syntax, implement hot-data alignment
  or introduce a per-target microcode cost model here (see [O0174](O0174-target-cost-models.md)).

## Observable behaviour

Given a nonconstant DWORD value `&H11223344`, when the four bytes are reversed,
then the result is `&H44332211` under every CPU target and optimization mode.
Given the same operation on a 486+ optimized target, then machine selection contains
`BSWAP`; given a 386 or an unoptimized target, it contains the existing lowering instead.
Given a partial permutation or a shared intermediate, then selection must not consume
an instruction whose value is still needed. Given `CVL(MKL$(v&))`, then the original
value and little-endian string bytes are unchanged.

Given a supported inline exchange instruction on a 486+ target, when assembled,
then the encoding and operand effects match the Intel instruction reference;
given a lower target without an equivalent lowering, then compilation diagnoses it.

## Sample

```basic
$CPU 80486
$OPTIMIZE SPEED
DIM v&, a&, b&, c&, d&
v& = CLNG(TIMER)
a& = v& AND &HFF&
SHIFT LEFT a&, 24
b& = v& AND &HFF00&
SHIFT LEFT b&, 8
c& = v& AND &HFF0000&
SHIFT RIGHT c&, 8
d& = v& AND &HFF000000&
SHIFT RIGHT d&, 24
PRINT HEX$(a& OR b& OR c& OR d&)
```

With the gate, the byte permutation can be emitted as `BSWAP EAX` (plus the
required operand moves); without it, the masks and shifts retain their existing semantics.

## Reference

Intel 486 Programmer's Reference Manual, section 3.11.5 (Byte Swap Instruction),
and Intel 64 and IA-32 Architectures Software Developer's Manual, volume 2,
instruction entries BSWAP, XADD and CMPXCHG:
https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html

Instruction encodings and architectural behavior are specification facts; no external
implementation code is incorporated.
