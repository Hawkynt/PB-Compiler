# O0091 — Partial-register hazards and false-dependency breaking

| | |
|---|---|
| **Status** | ✅ Implemented (target-gated independent byte widening) |
| **Stage** | Emitter / register allocation |
| **Source** | `Backend/InstructionSelector.cs` — `TryEmitByteExtension`; `Backend/Peephole.cs` — `FoldMemorySources`; `Backend/MachineEmitter.cs` — `EmitExtension`; `Backend/Spiller.cs` — `CanSpill`; `CodeGen/TargetCost.cs` — `PreferIndependentByteExtension` |
| **Verified by** | `O0091PartialRegisterHazardTests`, `tests/diff/O0091.BAS` (PB35/PB36 oracle battery), O0008's existing zero-idiom regressions |
| **Gate** | `--optimize` + SPEED + Pentium or later |
| **Related** | [O0058](O0058-386-register-allocation.md), [O0174](O0174-target-cost-models.md), [O0008](O0008-peephole-zero-idiom.md), [O0237](O0237-movzx-movsx-loads.md) |

## Specification

**Must:** given an optimized SPEED selection for the Pentium or P6 tier, when a
dynamic signed or unsigned byte is widened to a word or native dword, select
one `MOVSX` or `MOVZX` into a fresh wider register instead of composing the
result with partial writes and then reading the wider register. The
destination must not be a read operand; the source is read at its original
width, exactly once. A single-use adjacent byte load is folded into the
extension itself, so no intermediate byte register is written. Flags are unchanged. Apply the same rule to compiler
generated unsigned-byte runtime staging and integer-to-float staging.

**Must:** given a CPU floor below Pentium, SIZE, or optimization disabled,
keep the existing selection. Never emit a 386-only instruction on older
targets. Preserve signedness, the two-word public LONG ABI, memory access
widths, and allocator spill legality.

**Should:** reuse the existing flag-dead zero idiom (O0008) for independent
word/dword zero definitions; do not zero a wider physical register merely
because its low part is zero. On P6, recognized zeroing idioms can prevent
partial-register merge stalls; dependency elimination itself varies with
microarchitecture. An immediate MOV is architecturally independent of the
old destination, and XOR is not universally dependency-breaking on early P6.

**Could:** widen other independently proven narrow definitions when the
allocator can prove the other bits dead. **Won't:** rewrite arbitrary user
inline assembly, change the CPU floor, or introduce sub-register packing.

The repository's PB 3.5 grammar accepts CPU floors through 80386; the
PB 3.6 grammar accepts 80586 and the cost model also represents P6. The Pentium SPEED policy prefers direct extensions to the
multi-instruction staging sequence; P6 additionally benefits from avoiding
partial-register merges. The older tiers retain their current code shape.
The separate O0237 general 386 byte-load selection remains independent.

## Implementation and limits

The new machine instructions retain their source width through allocation;
only their source may be spilled directly to memory. Native dword widening
uses the existing pair bridge when a public LONG ABI consumer needs it.
The old staging remains for immediate values and earlier targets. General
physical-register alias analysis and speculative widening of unrelated byte
writes remain outside this pass. O0008 continues to handle flag-dead zero
constants with no architectural read of the previous destination.

## Reference

Intel Pentium Pro VTune documentation,
[Partial Register Stall](https://qcd.phys.cmu.edu/QCDcluster/intel/vtune/reference/LipsPro_Partial_Stall.htm),
and Agner Fog, [The microarchitecture of Intel and AMD CPUs](https://www.agner.org/optimize/microarchitecture.pdf),
section on partial register stalls. Architectural behavior is implemented
through the existing assembler; no external implementation code is reused.

## Example

```basic
$CPU 80586
$OPTIMIZE SPEED
DIM lo AS BYTE, hi AS BYTE, w AS WORD
lo = 1 : hi = 2
w = lo + hi * 256
```

The observable BASIC result is unchanged. For unsigned input 255 the widened
value is 255, for signed input -128 it is -128. The portable differential fixture uses `$CPU 80386` because it is parsed by
both dialects. The Pentium/P6 instruction shape and encoding are pinned by
`O0091PartialRegisterHazardTests` independently of the source fixture. Both
optimizer modes must preserve observable values; no timing threshold is a
correctness assertion.
