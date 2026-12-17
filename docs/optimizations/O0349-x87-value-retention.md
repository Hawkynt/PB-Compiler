# O0349 — x87 value retention across expressions

| | |
|---|---|
| **Status** | ✅ Implemented — private TBYTE single-use, multi-use and changing loop-carried residency |
| **Stage** | Machine IR, after selection and before scheduling/allocation |
| **Gate** | Optimizer (`MachineOptimizationState`) |
| **Source** | `Backend/X87StackOptimizer.cs` (`RetainMultiUseValues`, `RetainLoopValues`) |
| **Tests** | `X87StackOptimizerTests`, `BackendFloatPhiTests`, `BackendDialectDifferentialTests` |
| **Related** | [C0003](C0003-x87-scheduling.md), [O0348](O0348-x87-stack-scheduling.md), [O0005](O0005-register-residency.md) |

## What is implemented

Selection deliberately materializes floating SSA results in private TBYTE frame
cells. O0349 recognizes cells whose complete machine-IR reference set consists
of one `FSTP` definition plus `FLD` readers and can keep the defined value on
the x87 stack instead of writing and re-reading that cell.

For a multiply-used value the defining `FSTP` disappears. Each reader becomes
an x87 register-stack duplicate:

```text
FLD ST(i)
```

where `i` is proved from the number of transient expression values above the
resident value at that exact point. Intel defines `FLD ST(i)` as pushing a copy
of that x87 stack register, so each consumer receives its own top-of-stack copy
while the original remains available for later consumers.

The existing single-use cases remain: an adjacent private
`FSTP tbyte tmp / FLD tbyte tmp` pair disappears completely, and O0348 can keep
a completed left subtree below a proven-safe right subtree.

## Control-flow residency

Residency is not guessed from layout. The pass builds the machine CFG and a
block-dominator relation. A value may cross an edge only when:

- its defining block dominates every block in the residency region;
- every incoming executable edge to a resident block carries the same resident
  value;
- every outgoing edge either carries the resident value or all outgoing edges
  leave the region together;
- the transient x87 expression stack is empty at every crossed block edge.

A mixed loop branch therefore keeps the value resident on both the backedge and
the exit edge, then discards it in the dominated exit block. This permits a
loop-invariant value defined in a preheader to remain on the x87 stack across
iterations without giving the loop header different stack layouts on different
predecessors.

Several non-overlapping residency regions may be retained in one function.
Overlapping candidates are left materialized rather than trying to allocate two
independent persistent x87 values through the same region; that conservative
choice keeps the stack-state proof local and deterministic.

## Loop-carried values

Must: retain one changing private TBYTE value in a natural loop with a single
preheader definition and a single backedge definition. The preheader enters
with the initial value at ST(0); each loop block enters and leaves with exactly
one resident value and no transient expression values. A reader duplicates
ST(i) at its proven transient depth. The backedge definition replaces the old
resident with the newly computed value (FXCH, FSTP ST(0)) without a memory
round trip. All exits must enter dedicated blocks with no nonresident
predecessor; materialize the latest value once at the beginning of each exit,
before any consumer, call or return. A zero-trip exit therefore sees the
initial value.

Must: leave the original code unchanged when a definition does not dominate
the loop, a second entry or shared exit would mix stack states, a transient
could exceed seven entries, a call/clobber/unknown stack effect occurs while
resident, or the slot has references other than whole-cell FLD/FSTP. Narrow
stores of transient values remain in place and preserve rounding. The
optimizer gate remains unchanged.

Should: reuse the existing CFG, stack-depth proof and machine opcodes; test
zero-trip/exit, repeated updates, depth limits, rounding and rejection cases.
Could: retain multiple disjoint loops. Won't: allocate several simultaneous
persistent x87 values or introduce edge splitting, new opcodes or ABI changes.

Given a preheader, a loop with a changing accumulator and dedicated exits,
when the marked machine function is optimized, then the preheader and loop
contain no memory references to the accumulator, the latch replaces its
resident value, and each exit stores the current value before its first use.
Given an unsafe loop, the original materialized representation is retained.

## Depth, precision and barriers

The hardware stack has eight entries. Every modeled x87 instruction carries a
minimum transient-depth requirement as well as a stack delta. The pass rejects
a candidate if a consumer would address below the transient expression, if any
push could exceed eight entries, or if a block edge would be reached with a
transient value still live.

Only TBYTE temporaries qualify. F32/F64 stores remain semantic rounding
boundaries and are never removed or crossed by the expression-tree retention
proof. Calls, user inline assembly, explicit clobber windows, terminators inside
an unfinished expression, and x87 operations whose stack behavior is not
explicitly modeled stop residency.

The generated duplicates and pops use the first-class machine opcodes
`FldSt` and `FstpSt0`, ordered by the scheduler with other x87 instructions
and lowered through the existing native/software x87 emission paths.

## References

- Intel® 64 and IA-32 Architectures Software Developer’s Manual, `FLD` —
  `FLD ST(i)` pushes a copy of the selected x87 register; `FLD ST(0)` duplicates
  the current stack top.
- LLVM `X86FloatingPoint.cpp` — used as a behavioral/design reference for the
  requirement that x87 liveness and stack positions agree exactly across CFG
  edges. No LLVM implementation code is copied.
