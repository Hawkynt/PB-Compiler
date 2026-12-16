# O0056 — Reciprocal-multiply division by a constant

| | |
|---|---|
| **Status** | ✅ Implemented — signed and unsigned 16-/32-bit reciprocal division and remainder for positive and negative non-power-of-two constants under `$OPTIMIZE SPEED` |
| **Stage** | IR middle end + target selection (extends [O0004](O0004-strength-reduction.md)) |
| **Source** | `Ir/Passes/VerifiedArithmeticLowering.cs` — `LowerSignedReciprocal`, `LowerMagnitudeReciprocal`, `CreateUnsignedReciprocalPlan`, `MultiplyHighUnsigned`; `Backend/InstructionSelector.ReciprocalDivision.cs`, `Backend/InstructionSelector.cs` — `SelectWideMultiply`, `WordProductOperands`, `SelectWideUpperShift` |
| **Verified by** | `O0056MiddleEndTests`, `BackendDivisionTests.Execute_GivenConstantWideDivision_WhenSpeedOptimized_ThenOutputMatchesFaithfulCode` |
| **Related** | [O0004](O0004-strength-reduction.md), [R0003](R0003-string-engine.md) |

## The idea

Division by a power of two already lowers to a shift. Division by any *other*
compile-time constant can be lowered too, with the standard magic-number trick:
multiply by a fixed-point reciprocal and shift the high half down. On an 8086,
where `DIV`/`IDIV` costs ~80–160 cycles against `MUL`'s ~120 for a full 16×16
product plus a couple of shifts, the win is real; on a 386+ it is decisive.

It pairs naturally with a two-digit-table number formatter (see
[R0003](R0003-string-engine.md)), which is the biggest consumer of
divide-by-ten in PRINT-heavy code.

## Applies to

```basic
DIM n%, d%, r%
d% = n% \ 10
r% = n% MOD 10
```

## Baseline

```asm
    mov     ax, [n]
    mov     bx, 000Ah
    or      bx, bx
    jz      rt_err_div
    cwd
    idiv    bx               ; ~100+ cycles
    mov     [d], ax
```

## Signed INTEGER in the IR

`VerifiedArithmeticLowering` handles O0056 after the canonical/value passes. Under
`$OPTIMIZE SPEED`, a positive, non-power-of-two signed 16-bit constant divisor is
replaced by the ordinary target-neutral IR spelling of signed high multiplication:

```text
wide = sext i16 n to i32
product = wide * magic
high = trunc i16 (product >>a 16)
[high += n]                 ; only for magic values with the sign bit set
q = (high >>a shift) - (n >>a 15)
```

`MOD` reuses that exact quotient and computes `n - q * divisor`. No target-specific
`mulhi` pseudo-op is needed: C and LLVM receive normal widening/multiply/shift/trunc
operations and can optimize them against their own target cost model. The x86-16
selector recognizes the single-use `sext -> i32 mul -> ashr 16 -> trunc` shape and
selects the high DX half of one accumulator `IMUL`, so routed native code does not
fall through to the 32-bit multiply helper.

### Why it is exact

The `(multiplier, shift, add-back)` plan is **brute-force-checked at compile time
against every one of the 65 536 `int16` dividends** before it may be emitted. If
any value disagrees with signed truncate-toward-zero division, the candidate is
rejected and the genuine divide remains. The same exhaustive pass verifies the
remainder identity `n - q*d`, including negative dividends.

The derivation is the standard Granlund-Montgomery / signed magic-number method,
but the implementation is self-contained and the verification is the final
admission rule. This preserves PB's truncate-toward-zero `\` and dividend-signed
`MOD` semantics rather than trusting an algebraic rewrite on faith.

The `$ERROR` interaction is settled by [O0004](O0004-strength-reduction.md): a
nonzero constant divisor other than -1 raises neither Error 11 nor a quotient overflow.
The speed gate is intentional; ordinary/size-oriented optimization keeps the compact
`IDIV` rather than expanding the expression.

## LONG and unsigned reciprocal division

**Must:** under SPEED, signed INTEGER/LONG and unsigned WORD/DWORD constant
division and remainder use an exact reciprocal for every nonzero,
non-unit, non-power-of-two divisor. Negative signed divisors negate the
quotient, not the remainder. The full input bit range is supported, including
MINLONG and unsigned values with their top bit set. WORD expressions promoted
to LONG follow the signed LONG path, not a different language arithmetic rule.

**Must:** preserve ordinary/SIZE and faithful code generation, and preserve
the existing zero-divisor and signed MIN/-1 error/overflow behavior. Power-of-two
and unit divisors stay with their existing canonicalizations. Never introduce
a divide to implement the reciprocal; compute the remainder as the original
dividend minus quotient times the original divisor, in its original width.

**Should:** use ordinary target-independent casts, multiplications and shifts.
For the 32-bit high half, a zero-extended 64-bit product followed by a
logical shift and truncation exposes the exact high half. The x86 selector
uses one 32-bit accumulator MUL on 386+, or four unsigned word products
and a three-word carry chain in frame cells on 8086. When the high half
has exactly the add-back consumer shape, the selector also computes the
correction in pinned registers from those frame cells, preserving the
carry between the word operations. No new
runtime ABI or dependencies are required. Actual speed and code size vary
by target and are not correctness criteria.

**Could:** later select the entire high-half idiom as one native multiply
on targets with a wide accumulator. **Won't:** change 64-bit or floating-point
division, promotion rules, or the BASIC error model in this pass.

### Exact unsigned reciprocal

For a width w, a non-power-of-two divisor d > 1 and
s = floor(log2(d)), set B = 2^w and M = ceil(B * 2^s / d).
If M*d - B*2^s <= 2^s, the high w bits of n*M, shifted right by s,
are the exact quotient for 0 <= n < B. Indeed the upward rounding error
is strictly less than 1/d, so it cannot move a fractional quotient over
the next integer.

Otherwise use M = ceil(B * 2^(s+1) / d). Its error is less than d
and hence at most 2^(s+1). M lies between B and 2B; take h as the
high w bits of n*(M-B), then compute (h + ((n-h) >> 1)) >> s.
This is the overflow-free spelling of (n+h) >> (s+1).
All right shifts here are logical. This bound proves the formula for
the entire input domain; 16-bit signed plans retain their exhaustive check.

For signed LONG, form the unsigned magnitude using the sign mask
(x XOR mask) - mask in the original width, including MINLONG. Divide
that magnitude by abs(d) and restore the sign using the same identity.
For the signed INTEGER plan, reuse the positive-divisor reciprocal and
negate the quotient when the divisor is negative.

Split a 32-bit unsigned product into four 16-by-16 products p00, p01,
p10, p11 (low/high limbs). The high word is
p11 + (p01 >> 16) + (p10 >> 16) +
(((p00 >> 16) + (p01 AND 65535) + (p10 AND 65535)) >> 16).
The inner sum fits in 18 bits. All products fit in 32 bits.

References: Granlund and Montgomery, *Division by Invariant Integers
using Multiplication*, PLDI 1994 (https://doi.org/10.1145/178243.178249),
and the mathematical round-up explanation in
[Labor of Division, Episode I](https://ridiculousfish.com/blog/posts/labor-of-division-episode-i.html).
The extension is derived from these arithmetic identities and existing
repository code, not copied from external implementation source.

### Observable behavior (Given / When / Then)

- Given an eligible constant divisor and a nonconstant dividend, when SPEED
  lowering runs, then no divide/remainder remains and the IR verifies.
- Given signed minima/maxima, negative divisors, unsigned high-bit inputs,
  exact multiples and their neighbors, when the transformed expression is
  evaluated, then quotient and remainder match integer arithmetic.
- Given zero, signed -1, a variable divisor or an ordinary/SIZE objective,
  when this pass runs, then it does not replace these with reciprocal math.
- Given a routed DOS program using signed LONG or unsigned DWORD, when it is
  optimized for speed, then its output matches the unoptimized program.
