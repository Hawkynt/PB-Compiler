# O0037 — Fixed-point FOR counters

| | |
|---|---|
| **Status** | ✅ Implemented on the IR path |
| **Stage** | IR middle end |
| **Source** | [`FixedPointForCounters`](../../PowerBasic.Compiler/Ir/Passes/FixedPointForCounters.cs), registered in [`IrMiddleEndPipeline`](../../PowerBasic.Compiler/Ir/Passes/IrMiddleEndPipeline.cs) |
| **Tests** | [`FixedPointForCountersTests`](../../PowerBasic.Compiler.Tests/Ir/FixedPointForCountersTests.cs), [`FixedPointForExecutionTests`](../../PowerBasic.Compiler.Tests/Backend/FixedPointForExecutionTests.cs), `tests/diff/**/O0037.BAS` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Related** | [O0012](O0012-float-demotion.md), [O0075](O0075-silent-fixed-point.md) |

## What it is

A SINGLE/DOUBLE `FOR` counter whose constant bounds **and** step all sit on a
common power-of-two grid (`step = n × 2⁻ᵏ`) runs as a scaled 16-bit integer: the
loop compare and increment become plain `CMP`/`ADD`, and the float value is
materialized only where the body actually reads it (one `FILD` plus a multiply
by the exact power-of-two `2⁻ᵏ`).

For fractional counters, the smallest `1 ≤ k ≤ 16` putting `from`, `to` and `step` exactly on the grid is
chosen; if no such `k` exists, or any scaled value (including the first failing iterate) would leave signed 16 bits, the pass
declines.

The IR pass matches a two-input IEEE SINGLE/DOUBLE SSA phi, a constant
increment feeding its back edge, and an ordered header comparison whose
successful edge dominates the increment. A counter modified in the body or
whose address escapes cannot form this recurrence.

### Acceptance criteria

- **Must:** Given constant bounds and a nonzero step on a common binary grid,
  when SPEED optimization is enabled, replace the recurrence and its guard
  with signed i16 ADD and CMP. Prove that the first failing value also fits.
- **Must:** Given a counter read in the body or after NEXT (including early
  exit), reconstruct its original floating type exactly at the use. Given no
  float observation, do not introduce a conversion.
- **Must:** Given a non-grid constant, signed negative zero, zero step,
  unproved control flow, non-IEEE type, overflow risk, or an armed error
  handler/inline assembly, leave the original recurrence alone.
- **Must:** Given optimization disabled or the non-SPEED objective, leave
  fractional counters alone. Preserve observable results in every dialect.
- **Should:** Handle both ascending and descending loops, empty trip ranges,
  and non-aligned final bounds.
- **Could:** Share materializations within a block.
- **Won't:** General fixed-point arithmetic (O0075), runtime scale inference,
  or changing the existing integral-only demotion (O0012).

The proof uses the exact binary value of each typed constant, not its decimal
spelling. Scale by powers of two only; see David Goldberg,
[What Every Computer Scientist Should Know About Floating-Point Arithmetic](https://docs.oracle.com/cd/E19957-01/806-3568/ncg_goldberg.html).
No external implementation code is required.

## Sample

```basic
$OPTIMIZE SPEED
DIM t
FOR t = 0 TO 1 STEP 0.25
  PRINT t
NEXT
```

## Without the optimizer

Every iteration pays a full x87 compare with the status-word round trip:

```asm
Top:
    fld     dword ptr [t]
    fld     dword ptr [limit]
    fcompp
    fstsw   ax
    sahf
    ja      Done
    ...                      ; body
    fld     dword ptr [t]
    fadd    dword ptr [step]
    fstp    dword ptr [t]
    jmp     Top
Done:
```

## With the optimizer

`k = 2`, so the counter runs 0, 1, 2, 3, 4 in a 16-bit cell:

```asm
    mov     word ptr [bp-2], 0000h
Top:
    mov     ax, [bp-2]
    cmp     ax, 0004h
    jg      Done
    fild    word ptr [bp-2]        ; materialize only where the body reads it
    fmul    dword ptr [quarter]
    fstp    dword ptr [t]
    ...                            ; body
    add     word ptr [bp-2], 0001h
    jmp     Top
Done:
```

## Equivalent BASIC

```basic
DIM i%, t
FOR i% = 0 TO 4
  t = i% / 4          ' exact: 4 is a power of two
  PRINT t
NEXT
```

## Why it is safe

Bit-exactness is provable, not assumed: every iterate `i × 2⁻ᵏ` is exactly
representable (|i| ≤ 2¹⁵ here, far inside SINGLE's 2²⁴ exact-integer window) and
equals the genuine `FADD` chain `from + n × step`, while `FILD` followed by
`FMUL` by a power of two introduces no rounding. The counter cell ends on the
first failing value, matching the genuine `FOR`'s increment-then-test semantics.

## Limits

Only the loop counter is handled. Turning general float chains that carry a
provable constant scale into scaled-LONG arithmetic is
[O0075](O0075-silent-fixed-point.md).

The differential battery has no BASICA or GW-BASIC copy of `O0037.BAS`: under the
genuine interpreters the program never reaches `SYSTEM` and leaves `RESULT.TXT` empty
(train CI run 50170738971), so those oracles cannot compare it.
