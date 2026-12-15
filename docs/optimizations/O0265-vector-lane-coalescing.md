# O0265 — Vector lane register coalescing

| | |
|---|---|
| **Status** | ✅ Implemented for current packed arithmetic and ordered multiply-add chains |
| **Stage** | Register allocation (packed runtime) |
| **Source** | `Ir/Passes/PackedLoopVectorization.cs`, `Ir/Analysis/IrLoopDependenceAnalysis.cs`, `Backend/PackedLaneAllocator.cs`, `Backend/RuntimeAbi.cs`, `Runtime/DosRuntime.Packed.cs` |
| **Tests** | `CodeGen/O0265VectorLaneCoalescingTests.cs`, `Backend/PackedLaneAllocatorTests.cs`, `Ir/O0265PackedAddressTests.cs` |
| **Related** | [O0176](O0176-register-pressure-scheduling.md), [O0143](O0143-slp-vectorization.md), [O0144](O0144-interleaved-access-vectorization.md) |
| **Split from** | [O0176](O0176-register-pressure-scheduling.md) |

## The idea

Vector code pays for **data movement between lanes**: a shuffle to bring
operands into matching positions, a move to satisfy a two-operand instruction's
destination. Assigning related vector values to registers whose lane layout
already matches removes those shuffles.

## Applies to

```basic
$CPU 80586 SSE2
$OPTIMIZE SPEED
FOR i% = 0 TO 999
  c%(i%) = a%(i%) * b%(i%) + d%(i%)
NEXT
```

Here the multiply's destination and the add's first operand want to be the same
register, or a `MOVDQA` appears between them.

## Specification

The DOS packed-loop path currently selects whole 16-bit vectors in the
runtime, not in the scalar machine allocator. For the multiply-add chain
`c(i) = a(i) * b(i) + d(i)`, the intermediate product has the same lane
layout as the final result: lane k is iteration i+k. It has no other use.
Allocate the product and sum to the same full-width register. MMX/SSE2
requires the first input and output to coincide; VEX/EVEX permits them to
differ, but needs no copy or shuffle for this layout either.

- **Must:** select only the existing unchecked, near, unit-stride counted
  loop shape, with three 16-bit source loads and one store. Prove the full
  trip's affine, in-bounds, non-wrapping address progression using O0172.
  Reject shifted destination/source overlap, escaping intermediates and
  checked arithmetic.
  Preserve the final counter, scalar remainder, wraparound and MMX EMMS.
- **Must:** the packed body contains a load, PMULLW, PADDW and store in one
  vector register, with no intermediate move or shuffle.
- **Should:** retain the existing speed/CPU and minimum-trip policy.
- **Could:** extend to additional single-use arithmetic chains.
- **Won't:** coalesce arbitrary permuted/subregister lanes, live-across-call
  vector values or user-authored inline assembly. Those require a vector
  machine IR; SLP and interleaved packing are separate planned passes.

## Observable behaviour

- Given a qualifying multiply-add loop and MMX/SSE2, when speed optimization
  is enabled, then both packed operations use the same accumulator.
- Given AVX2/AVX-512, when the same loop is lowered, then the non-destructive
  instruction forms require no intermediate copy either.
- Given a scalar tail or wraparound inputs, when executed, then output
  agrees with the unoptimized loop.
- Given no SIMD, optimization off, or a potentially loop-carried shifted
  overlap, when compiled, then the chain is not selected.

Reference: Intel instruction-set reference,
[PMULLW](https://intel.github.io/SDM/instruction/PMULLW.html) and
[PADDW](https://intel.github.io/SDM/instruction/PADDB-PADDW-PADDD-PADDQ.html).
Original implementation using the existing assembler and packed-loop ABI;
no external implementation code is reused.

## Allocation contract

The packed allocator records the logical lane at each physical lane position.
Operands and the required result must agree position by position; unequal
layouts decline the copy-free plan, rather than silently mixing lanes. A
register can become the result only at its last use. For two-address forms,
prefer the dead first operand, then a dead second operand if the operation is
commutative. If both survive, a free register requires a copy of the first
operand. Three-address forms can instead write a free register directly,
without a copy; they can also reuse the dead second operand without swapping.
If no legal register is available, decline. Memory operands cannot be reused
as registers. Register candidates must be of the same vector width/class.

Given mismatched lane positions or an unavailable destination, allocation
must decline; given a surviving first input and a free destination, legacy
forms require a copy and three-address forms do not. Given compatible dead
inputs, allocation must prefer reuse. The runtime consumes this plan for
its current ordered full-width packed arithmetic; arbitrary permutations,
spill insertion, and cross-block vector IR are not currently emitted.
