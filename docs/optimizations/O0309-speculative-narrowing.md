# O0309 — Speculative integer narrowing

| | |
|---|---|
| **Status** | ✅ Implemented — guarded scalar loops and indexed word products |
| **Stage** | Mid-end |
| **IR** | ✅ `Ir/Passes/SpeculativeIntegerNarrowing.cs` |
| **Source** | `Ir/Passes/SpeculativeIntegerNarrowing.cs`, `Ir/Passes/ProvenIntegerNarrowing.cs` |
| **Gate** | `$OPTIMIZE SPEED` |
| **Verified by** | `SpeculativeIntegerNarrowingTests`, `BackendDialectDifferentialTests.Run_GivenWideArrayElements_ThenSpeedAndGenericProductsAgree`, `tests/diff/SPNARROW.BAS` |
| **Related** | [O0221](O0221-operation-narrowing.md) operation narrowing, [O0057](O0057-storage-narrowing.md) storage narrowing, [O0304](O0304-guarded-specialization.md) guarded specialization |

## What it is

O0221 narrows a 32-bit operation when the value lattice can prove the required word range statically.
O0309 speculates on a word range only with a runtime guard; the generic 32-bit operation remains
the authority for values outside that range. The ordinary optimization objective does not
introduce these versions because they spend code size for speed.

### Invariant scalar guards

For a canonical single-exit loop, the pass may:

1. put one signed `-32768..32767` or unsigned `0..65535` range guard for each invariant scalar in the preheader;
2. clone the loop once;
3. execute a narrowed fast clone when every guard succeeds;
4. execute the original wide loop unchanged when any guard fails; and
5. form the required exit phis so both versions remain valid SSA.

The profitability fence accepts at most two guarded scalars and at most 96 instructions in the cloned
region. A multiply is enough to justify versioning; otherwise at least two narrowable operations must share
the guard.

The operations admitted in the fast clone are:

- `i32/u32` comparisons whose two operands fit the corresponding 16-bit range;
- `i32/u32` `add`, `sub`, and `mul` when both operands and the mathematical result fit that range;
- `i32/u32` `mul` with two word-sized operands even when its mathematical result needs 32 bits.

A word result is sign- or zero-extended back to the original 32-bit SSA type. A widening product
uses the existing O0221 representation: the factors are word values extended to 32 bits before the
multiply. The 16-bit native selector recognizes this form and can compute the full DX:AX product,
without introducing a new IR instruction or truncating the result.

### Indexed element guards

When no invariant scalar plan applies, a multiply in the body of a canonical loop may use an
indexed-load guard. One operand must be an indexed load in the same block, and the other must
already be proved word-sized. The pass splits immediately before the multiply, after the load
and preceding side effects. A range check of that SSA value selects the fast widening product
or the original wide product; their results join in a 32-bit phi. The continuation and loop
latch keep their original semantics. The fallback is not eligible for the same guard again,
because the load and generic multiply are now in different blocks.

For example, the IR for this shape can narrow an in-range element without assuming that all
elements fit, or losing the high half of the product:

```basic
DIM i%, a&(0 TO 999), s&

FOR i% = 0 TO 999
  s& = s& + a&(i%) * 2
NEXT
```

This is a per-element guarded alternative to an aggregate preheader scan. A guard may cost more
than it saves for some inputs or targets; the transformation is SPEED-only and does not promise
a particular measured speedup. Aggregate value profiles could later refine profitability, but
there is no profile-based proof or aggregate scan in this implementation.

## Safety boundary

- No outside entry into a cloned body, address-taken block, error-handler or inline-assembly function.
- One unconditional preheader and latch, one exit reached only from the header.
- Only a scalar SSA value available before the loop may be used for a preheader guard.
- An indexed guard uses the value already loaded, never an address, a second load, or a previous
  iteration's value. A zero-trip loop performs no new memory accesses.
- Addition and subtraction remain wide when the result could overflow a word. Every signed
  word-by-word product fits a signed 32-bit integer, and every unsigned word-by-word product fits
  an unsigned 32-bit integer.
- No declared range is inferred for mutable storage; no aggregate value profile is treated as proof.

## Observable behavior

- Given a guarded LONG or DWORD operand and a word-sized factor, when the loop is versioned,
  then the fast product retains its full 32-bit value and the wide fallback remains intact.
- Given an indexed load and a word-sized factor, when the loaded value is in range, then the
  multiply uses widened word operands; otherwise the original wide multiply runs.
- Given a zero-trip loop or an out-of-range element, when executing the optimized loop, then
  no extra load occurs and the output matches the unoptimized loop.

## References and licensing

Original managed implementation; no dependency or external implementation code copied.
The existing O0221 widened-word representation and PB-Compiler's own SSA and range analysis are
reused. Reference material for legality and profitability:

- LLVM InstCombine contributor guide: <https://llvm.org/docs/InstCombineContributorGuide.html>
- MLIR arithmetic dialect: <https://mlir.llvm.org/docs/Dialects/ArithOps/>
- LLVM Language Reference, integer multiply: <https://llvm.org/docs/LangRef.html>

LLVM is Apache-2.0 WITH LLVM-exception; PB-Compiler is LGPL-3.0-or-later.
