# O0089 — Sign- and zero-extension elimination

| | |
|---|---|
| **Status** | ✅ Implemented — known-bit round trips and target extension selection |
| **Stage** | IR mid-end + emitter |
| **Source** | `Ir/Passes/KnownBitsSimplify.cs` — `CollapseExtension`; `Ir/Passes/DemandedBits.cs`; `Backend/InstructionSelector.cs` — `KnownExtensionWord`, `TryEmitByteExtension` |
| **Gate** | `--optimize`; extending moves additionally require O0091's Pentium-or-later SPEED cost decision |
| **Verified by** | `ExtensionEliminationTests`, `DemandedBitsTests`, `BackendExtensionEliminationTests`, `BackendByteWideningTests` |
| **Related** | [O0016](O0016-value-fact-analysis.md), [O0090](O0090-demanded-bits.md), [C0001](C0001-386-codegen.md) |

## The idea

Widening conversions are emitted structurally — a `BYTE` read zero-extends, a
`SBYTE` read sign-extends (`CBW`), a 16→32 promotion sign-extends (`CWD`) — even
when the extra width is never observed or is already known to have the required
bits. Such conversions should disappear before instruction selection whenever
the proof is target-independent.

## Implemented

The `$OPTIMIZE SPEED` demanded-bits pass removes the canonical lossless round
trip

```text
trunc (zext x to W) to sizeof(x)
trunc (sext x to W) to sizeof(x)
```

by replacing the truncation directly with `x`. Integer signedness is an
interpretation rather than a storage distinction in this IR, so the proof uses
`IrType.SameStorage`: the original bit pattern is exactly the result. DCE then
collects the unused extension.

This matters for zero-overhead wrappers and generic code that widens an input for
an intermediate API but immediately returns it through the original narrow type:
there is no residual `MOVZX`, `MOVSX`, `CBW`, `CWD`, mask or helper call merely
because the source abstraction widened internally.

The reverse round trip, `zext/sext(trunc x to N) to W`, is an identity only
when the original wide SSA value already has the required bits. The O0016
known-bits meet supplies this proof for bitwise expressions, selects and phis.
Memory forwarding and Mem2Reg expose the stored value without guessing about
unforwarded loads. DCE removes the now-unused casts.

For genuinely narrow values the selector still defines every required bit.
A known sign permits an immediate upper word, avoiding a sign smear or CWD.
Where O0091 prefers extending moves (Pentium-or-later SPEED), byte widening
emits MOVZX/MOVSX, selecting MOVZX for a provably non-negative signed byte as well. If the round trip is an identity,
the original wide value is reused instead. A genuinely wide observation
(including conversion to floating point) never loses a required extension.

## Acceptance specification (O0089)

**Must:** given an integer value of width W (up to 64 bits), truncated to N < W
and extended back to W, when every discarded bit is proven zero for ZExt, or
every discarded bit and the retained sign bit are proven all zero or all one
for SExt, then replace the entire round trip with the original W-bit value.
Unknown or conflicting bits must retain the conversion. All uses of the
result, including wide integer and floating-point consumers, must see exactly
the same bits. Signedness is a storage interpretation, not a proof.

**Must:** given a wide phi or select, the same proof must hold for every
incoming value; given a forwarded memory read, use the resulting SSA value,
never infer facts from an unforwarded load. Reuse O0016 and the existing
memory optimization rather than introducing a second lattice or alias analysis.

**Must:** given a signed widening whose input sign is known, the x86 selector
may materialize the upper word(s) directly as zero or FFFF rather than smear
the sign. Where O0091's cost decision prefers extending moves (Pentium-or-later
SPEED), a remaining byte-to-word widening uses MOVZX or MOVSX; an already-wide equivalent value needs only ordinary
moves. Neither a known byte sign nor a narrow memory operand alone proves that
the rest of a physical register is initialized. Do not widen a memory access.

**Should:** preserve the existing 8086 and optimizer-off paths and check the
boundary values, mixed incoming paths, unknown inputs, and genuine wide uses.
Run the existing dialect differential suites in both optimizer modes.

**Could:** improve further target cost choices without altering the ABI.
**Won't:** change register residency, float conversion semantics, or memory
alias rules as part of this optimization.

### References

- [LLVM Language Reference — conversion operations](https://llvm.org/docs/LangRef.html):
  fixed-width truncation, zero filling and sign replication.
- [x86 instruction reference](https://learn.microsoft.com/en-us/windows-hardware/drivers/debugger/x86-instructions):
  MOVZX/MOVSX and ordinary data movement.

The implementation is derived from these semantics and the repository's existing
known-bits domain; no external implementation code is reused.
