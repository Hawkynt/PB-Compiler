# O0016 — Value-fact analysis (intervals, known bits, congruences)

| | |
|---|---|
| **Status** | ✅ Implemented — intervals, known bits and fixed-width congruences form the reduced IR product (storage narrowing is [O0057](O0057-storage-narrowing.md)) |
| **Stage** | IR middle end (analyses) |
| **Source** | `Ir/Analysis/IrRangeAnalysis.cs`; `Ir/Analysis/ValueRange.cs`; `Ir/Analysis/IrKnownBitsAnalysis.cs`; `Ir/Analysis/ValueCongruence.cs`; `Ir/Analysis/ReducedIntegerFacts.cs`; `Ir/Analysis/IrCongruenceAnalysis.cs`; `Ir/Analysis/IrValueFacts.cs`; `Ir/Passes/RangeCheckElim.cs`; `Ir/Passes/KnownBitsSimplify.cs` |
| **Gate** | `--optimize` |
| **Verified by** | `IrCongruenceAnalysisTests`, `IrValueFactsTests`, `IrKnownBitsAnalysisTests`, `KnownBitsSimplifyTests`, `FactProvenRemainderTests`, `RangeCheckElimTests`, `RangeComparisonFoldingTests`, `DIFF77/78/79/80/87/89/92/93/112.BAS`, `SelfDifferentialTests` |
| **Related** | [O0017](O0017-sccp.md), [O0013](O0013-promotion-lowering.md), [O0057](O0057-storage-narrowing.md) |
| **Split into** | [O0217](O0217-bounds-check-elimination.md), [O0218](O0218-range-comparison-folding.md), [O0219](O0219-overflow-check-elimination.md), [O0220](O0220-divide-guard-elimination.md), [O0221](O0221-operation-narrowing.md), [O0222](O0222-identity-operation-removal.md), [O0223](O0223-constant-result-folding.md), [O0224](O0224-bounded-multiply-off-fpu.md) |

## What it is

Three abstract domains describe an integer SSA value, because an interval is only one way to be ignorant:

| Domain | Knows | The question only it answers |
|---|---|---|
| `IrRangeAnalysis` | `[lo, hi]` | `x MOD 2` is never 2 |
| `IrKnownBitsAnalysis` | which bits are always 1 / always 0 | `x AND 12` is never 5 |
| `IrCongruenceAnalysis` | `v ≡ r (mod m)` | a bounded `3*x+1` is never 2 |

The shared `IrValueFacts` facade exposes the reduced integer product at a
program point, while nullness and alignment remain independent pointer domains.
The analysis cache owns the dependencies and invalidates them after IR changes.

### Requirements and observable behavior

**Must:** use fixed-width bit patterns for congruences (modulus 0 denotes an
exact value, 1 denotes unknown). Join uses the gcd of both moduli and the
difference of residues. Addition, subtraction and multiplication use
integer congruence arithmetic, then account for wrap modulo 2^width; retain
non-power-of-two factors only where unsigned pattern bounds exclude wrap.
Truncation accounts for wrap, zero extension preserves the pattern, and sign
extension either translates the residue by the known high-bit contribution
or joins both possibilities. Phis and selects join their inputs. Unsupported
operations, unknown loads and incomplete fixed points must conservatively
return unknown. Integer widths above 64 remain outside the known-bit and
congruence domains.

**Must:** keep, beside the pattern congruence, the congruence of the value as
its type interprets it (signed or unsigned), retaining odd factors only where
operand ranges prove that addition, subtraction or multiplication cannot wrap.
Pattern space cannot express a signed set that crosses zero (`(x AND 7) * -10`
is `{0} ∪ {2^16 - 10k}`); once a value is known to stay on one side of zero,
its mathematical congruence translates back into the pattern congruence and
joins the reduction ([O0218](O0218-range-comparison-folding.md)).

**Must:** reduce the domains together: interval bounds and known bits constrain
the pattern hull; congruences tighten its endpoints; a singleton becomes exact
in all domains, common high bits of a hull and common low bits of a congruence
become known bits, and contiguous known low bits constrain the congruence.
Preserve signed interpretation when returning a mathematical interval;
unsigned 64-bit intervals remain conservative when not representable by
`ValueRange`. Never use an empty or contradictory product to prove a check.

**Must:** route integer comparison folding through the shared facts, including
incompatible congruences and bit masks. Preserve existing pointer behavior,
guard behavior and independent analysis invalidation. Do not remove a trapping
instruction merely because its result is known.

**Should:** reuse the product for known-bit simplifications and range consumers
where the IR snapshot is stable. **Could:** add more transfer functions later.
**Won't:** change dialect semantics, storage narrowing (O0057), or add dependencies.

- Given an unknown integer divided by two and multiplied by two, when its
  result is compared to one, then equality is false and inequality is true.
- Given a zero-extended byte multiplied by three, when compared to a value
  not divisible by three, then equality is false; given wrapping arithmetic
  without a no-wrap proof, that inference must not be made.
- Given a select or phi of 1 and 7, when queried, then the interval is [1,7],
  the residue is 1 modulo 6 and the low bit is known one.
- Given a dominating range guard, when only one congruent value remains,
  then the product is exact at that point, not at a reconverged block.
- Given unknown inputs, unsupported operations, signed casts, wrap boundaries
  and cyclic phis, when queried, then all possible runtime patterns remain
  represented and an undecided comparison remains unchanged.

[O0223](O0223-constant-result-folding.md) consumes the same product: a constant
remainder folds when the congruence and the sign of the dividend's interval fix
its mathematical residue.

**This page covers the analyses themselves.** What the facts are *used for* is
a set of separate entries (see *Split into* above): bounds, overflow and
divide-guard elimination, comparison folding, operation narrowing, identity and
constant-result removal, and keeping a bounded multiply off the FPU.

The interval transfer functions cover `+ - *`, signed and (non-negative)
unsigned `\`/`MOD`, `AND`, `OR`/`XOR`, shifts by a constant, and the integer
casts; anything else is the type's whole range. Known bits cover constants,
`AND`/`OR`/`XOR`, constant shifts, low zeros of arithmetic, truncation and extension,
selects and phis. Reduced point facts feed these transfers without modifying the independent solvers.

## How ranges are computed

`IrRangeAnalysis` has two halves:

1. **A global fixpoint over the def-use graph.** Every instruction starts
   empty, constants and type bounds seed the leaves, and the blocks are swept
   in reverse postorder until nothing moves. A phi joins its incoming edges; a
   growing endpoint is **widened** to its type's bound after three sweeps, and
   descending sweeps then recover what widening gave away.
2. **A per-block refinement from dominating branches.** `RangeAt` re-evaluates
   an expression at the block that uses it, intersecting each leaf with what
   the dominating conditional edges prove about it — `i` is at most 10 inside a
   body guarded by `i <= 10`. Most bounds-check elision comes from here.

A result that does not fit its fixed-width type falls back to the type's whole
range (`ValueRange.Fit`), and a truncation keeps its operand's range only when
it already fitted. A sign extension of an unsigned source, or a zero extension
of a possibly negative one, yields the range that conversion can produce rather
than the operand's.

## How congruences and reductions are computed

The congruence solver starts with unvisited definitions and joins incoming
classes by gcd, including the residue difference. A loop with an odd initial
value and an even stride converges to the odd class. If the bounded solve does
not converge, its optimistic answers are discarded. Independent range and
bit facts remain available.

For every query, the product combines the congruence with the contiguous low
known bits using generalized CRT, then intersects the interval and bit hull.
Signed intervals are split at the sign boundary before mapping to unsigned
patterns. Endpoints are rounded inward to members of the class; common high
bits and singleton values flow back into the other domains. Reduction is
bounded to three rounds, so it may leave precision on the table but cannot
exclude an actual value. Program-point refinement re-evaluates arithmetic,
casts and selects from reduced operands to a bounded depth; phis use the
global solution. No query traverses an unbounded recurrence.

The shared facts answer equality from incompatible residues, bit masks or
disjoint pattern hulls, and ordering from ranges only when their interpretation
matches the predicate. The known-bit pass collects replacements before
rewiring SSA; analysis prerequisites are invalidated with value changes.

## Sample

```basic
$ERROR BOUNDS ON
DIM a%(0 TO 99), i%, h%
FOR i% = 0 TO 99
  a%(i%) = i%
NEXT
h% = a%(h% AND 63)
PRINT (a%(0) \ 2) * 2 = 1        ' provably FALSE, whatever a%(0) is
```

## Without the optimizer

```asm
    ; per array access, under $ERROR BOUNDS
    mov     ax, [i]
    cmp     ax, 0000h
    jl      rt_err_arr
    cmp     ax, 0063h
    jg      rt_err_arr
    ...
    ; and the comparison is really computed
```

## With the optimizer

```asm
    ; the counter's range is [0,99] and the array's is [0,99]: no check at all
    ...
    ; h% AND 63 is bounded to [0,63], inside [0,99]: no check
    ...
    xor     ax, ax           ; the comparison folded to FALSE (bit 0 is always 0)
```

The final comparison is impossible because the multiplication guarantees a zero low bit, independent of the quotient.

## Equivalent BASIC

```basic
$ERROR BOUNDS OFF            ' but only for the accesses that provably cannot fail
...
PRINT 0                      ' the impossible comparison
```

## Why it is safe

- **Everything over-approximates.** An unknown leaf is its type's whole range,
  an unmodelled operation is the type's range, and a value loaded from memory
  is never assumed to be anything but its type. A consumer may act only when
  the whole interval qualifies.
- **Every range describes runtime values.** A result that would leave its
  fixed-width type is not kept as a mathematical hull; it falls back to the
  whole type, so a consumer never mistakes `60000` for the value of a wrapped
  INTEGER.
- Bit facts survive two's-complement wrapping (wrapping is arithmetic modulo
  2ⁿ, which leaves the low n bits where they were), so they need no
  dialect-dependent exactness proof. Unsupported operations are unknown.
- The analyses work on SSA values, so a value has one definition and memory
  is never reasoned about: a variable only has a range once `Mem2Reg` has
  promoted it.

## References

The design was cross-checked against LLVM's `ConstantRange`/value-tracking model,
where binary operators map operand ranges to result ranges, and against GCC's
VRP description, which explicitly propagates ranges of values rather than only
constants. The congruence domain follows Philippe Granger, [Static analysis of arithmetical congruences](https://doi.org/10.1080/00207168908803778), and the public [LLVM ConstantRange API](https://llvm.org/docs/doxygen/classllvm_1_1ConstantRange.html). No implementation code was copied; the formulas and reduction are independently implemented for PB's fixed-width semantics. No external dependency is needed.
