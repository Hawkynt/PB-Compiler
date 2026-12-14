# O0090 — Demanded bits and truncation pushed into the producer

| | |
|---|---|
| **Status** | ✅ Implemented — backward low-bit demand and producer narrowing under `$OPTIMIZE SPEED` |
| **Stage** | IR mid-end |
| **Source** | `Ir/Passes/DemandedBits.cs`, `Ir/Analysis/IrDemandedWidths.cs` |
| **Verified by** | `DemandedBitsTests`, `IrVerifier`, `SelfDifferentialTests`, `tests/diff/O0090.BAS` |
| **Related** | [O0016](O0016-value-fact-analysis.md), [O0057](O0057-storage-narrowing.md), [O0089](O0089-extension-elimination.md) |

## Requirements

- **Must:** preserve every observable bit and all runtime checks. Compute a backward
  fixpoint of demanded low-bit widths, joining multiple uses by maximum.
- **Must:** propagate through wrapping integer add, subtract, multiply, bitwise
  operators, integer casts, constant shifts, selects and phis, including loops.
  A narrowing store observes the width of its explicitly truncated SSA operand;
  never change the memory layout or calling convention.
- **Must:** treat division, comparisons, calls, unknown operations, variable or
  out-of-range shift counts and other observations as full-width consumers.
- **Should:** erase identities using O0016 known-zero/known-one facts, including
  nonliteral masks, and eliminate redundant extension/truncation pairs.
- **Should:** narrow to supported scalar widths only when target policy permits.
- **Could:** track arbitrary noncontiguous demanded masks in a future refinement.
- **Won't:** narrow checked arithmetic across a check, change memory layout,
  speculate about an unknown shift count, or change floating-point precision.

## Transfer and rewrite

A demand of N means bits 0 through N-1 must be preserved; zero means no demand.
Wrapping add/subtract/multiply and bitwise operations require at most N low bits
of both operands. A left shift by K needs at most N-K input bits (conservatively
at least one). Right shifts require N+K input bits, clamped to the original
width; an arithmetic right shift can only execute at a smaller width if none
of the demanded result bits depend on the new sign bit. Casts clamp the demand
to the source width, and phi/select alternatives inherit the result demand.
The select condition is always observed at full width. Unknown consumers
seed full demand on every operand. A finite monotone maximum reaches a
fixpoint even through cyclic phis.

Choose the smallest supported width (8, 16, 32 or 64) meeting the demand and
the target floor, and for shifts keep the count valid at that width. Right
shifts also require room for all N+K source bits. A narrower result may be
zero-extended to the original SSA type as a temporary bridge; its high bits
are unobservable by the demand proof. Truncations remove those bridges.
Phi incoming conversions are placed on predecessor edges and the bridge
follows the phi prefix. Ordinary DCE and instruction combining clean up
unused operations and conversions. The native arithmetic cost model can
decline a narrowing that does not reduce native scalar work.

The proof is modular arithmetic, not a range proof: carries and borrows travel
towards more significant bits, and the low N product bits are independent of
higher operand bits. Runtime checks are separate SSA observers and retain
their full operands. The transformation does not assume the source dialect
wraps: only already-lowered integer operations qualify.

## Observable behaviour (Given / When / Then)

- Given a wide arithmetic chain feeding a narrow return or store, when speed
  optimization runs, then eligible producers execute at narrower widths.
- Given a wide phi merging values (including a loop backedge), when only its
  low bits escape, then the narrow phi preserves edge dominance and values.
- Given a constant shift, when narrowing is profitable, then all required
  source bits and the original shift count are retained.
- Given a second wide consumer or an unknown operation, when demands join,
  then its observed bits remain intact.
- Given a nonliteral neutral mask or an extension discarded by truncation,
  when known bits prove equivalence, then the redundant operation disappears.
- Given the same BASIC program with and without optimization, then output is
  identical; the dialect oracle corpus remains the acceptance gate.

## References

[LLVM Language Reference](https://llvm.org/docs/LangRef.html), integer arithmetic,
shift and truncation semantics. LLVM is Apache-2.0 with LLVM exceptions; only
the public semantics were consulted, and the transfer/rewrite implementation is
independent and uses the existing PB SSA and known-bits abstractions.
