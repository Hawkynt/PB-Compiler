# O0087 — Rematerialization

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Register allocation |
| **Source** | [Spiller.cs](../../PowerBasic.Compiler/Backend/Spiller.cs), [LinearScanAllocator.cs](../../PowerBasic.Compiler/Backend/LinearScanAllocator.cs), [TargetCost.cs](../../PowerBasic.Compiler/CodeGen/TargetCost.cs) |
| **Tests** | [O0087RematerializationTests.cs](../../PowerBasic.Compiler.Tests/Backend/O0087RematerializationTests.cs), [BackendSpillTests.cs](../../PowerBasic.Compiler.Tests/Backend/BackendSpillTests.cs), [BackendSpillTerminationTests.cs](../../PowerBasic.Compiler.Tests/Backend/BackendSpillTerminationTests.cs) |
| **Related** | [O0058](O0058-386-register-allocation.md), [O0086](O0086-spill-slot-reuse.md), [O0001](O0001-constant-folding.md) |

## The idea

When an allocator runs out of registers it spills — a store now and a reload
later. But some values are cheaper to *recompute* than to store and reload: a
constant (`0`, `1`, a literal), an address (`LEA` of a fixed cell), or a trivial
expression over values that are still live (`i + 1`).

On an 8086, `XOR AX,AX` is 2 bytes and 3 cycles against a store plus a reload at
two memory accesses — so rematerialization is not a micro-optimization, it is
usually the correct choice for anything constant.

## Applies to

```basic
DIM i%, j%, k%, base%
' a register-pressured region where the constant 1 and base%+1 are both live
```

## Contract

**Must:** allocation failure may shorten a uniquely defined virtual value by
recreating a flag-neutral, non-memory-reading, non-trapping single instruction
at its uses: immediate or symbolic-offset MOV, fixed-cell LEA, or LEA with
one unchanged virtual base/index and a displacement. Preserve operand widths
and pending call staging. Reject multiple definitions, two-register LEAs,
non-frame physical inputs, segment overrides, and inputs overwritten between
definition and use. Insertion must not precede the dependent definition.

**Should:** in the optimized allocation attempt, reuse the existing target cost
model to compare estimated instruction bytes against direct frame-cell spilling
or an explicit store/reload split. For SPEED on early x86, prefer a cheap
single-instruction recipe over memory traffic. A dependent recipe must use an
input already live at the insertion point. Do not extend input lifetimes merely
for an optional optimization.

**Must:** retain the plain allocator's legal rematerialization fallback, including
when optimization is disabled; it may extend a stable virtual input's lifetime
if allocation subsequently succeeds. No new spill slot is required for a
successfully rematerialized value. The existing decreasing progress measure
must continue to govern every retry.

**Could:** refine estimated encoding sizes and dynamic execution frequencies
when O0174 provides more detailed prices.

**Won't:** clone arbitrary arithmetic sequences, memory reads, trapping or
flag-writing operations, or introduce a separate allocator.

## Now

The existing spiller rebuilds the original `MOV` or `LEA` at each use with a
fresh virtual register, preserving FLAGS rather than substituting a flag-writing
`XOR` for zero. The optimized coalesced attempt asks `TargetCost` first; the
plain allocation fallback retains legal reconstruction for routing correctness.
A direct spill is priced differently from a split because x86 can often fold
the frame access into the original instruction. The byte estimate assumes a
short frame displacement and is a static heuristic, not a cycle guarantee.

## Behaviour and verification

- Given a constant or symbolic address live across a full register clobber,
  when allocation succeeds by rematerialization, then the original long range
  is gone and no spill slot is added.
- Given a cheap LEA whose virtual input is already live and unchanged, when
  pressure calls for rematerialization, then its use receives the same address.
- Given a rewritten input, a non-frame physical input, a multiple-definition
  value or an unsafe insertion point, when the spiller considers the recipe,
  then it leaves that definition untouched.
- Given a frequently used immediate with a legal cheaper direct frame spill,
  when optimizing for size, then the cost model rejects repeated materialization.
- Given the compiler's existing oracle corpus, when run in both optimizer modes,
  then observable output remains byte-identical in every dialect.

Reference: Briggs, Cooper and Torczon, *Rematerialization*, PLDI 1992
(https://doi.org/10.1145/143103.143143). The implementation extends the
repository's existing spiller independently; no external implementation is
copied.
