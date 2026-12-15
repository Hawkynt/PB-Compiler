# O0333 — Lookup-table elimination

| | |
|---|---|
| **Status** | ✅ Implemented — bounded byte/word tables and canonical initializer loops replaced by exact modular formulas under target cost and whole-object proofs |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/LookupTableElimination.cs` |
| **Gate** | `--optimize` |
| **Verified by** | `DataRepresentationOptimizationTests`, `LookupTableEliminationTests`, `OptimizeAllDialectsTests`, `IrPassManagerTests` |
| **Related** | [O0332](O0332-lookup-table-generation.md), [O0174](O0174-target-cost-models.md), [O0004](O0004-strength-reduction.md) |

## The idea

The reverse trade. Where a table's contents are a **simple function of the
index**, recomputing can beat loading — and the table itself disappears from the
image.

## Original v1 subset

The original `LookupTableElimination` considered only read-only 256-byte objects whose every
index is provably in the byte domain. It recognizes six exact total functions:
constant, identity, `index AND mask`, `index OR mask`, `index XOR mask`, and
wrapping `index + constant`.

The bitwise-mask candidates are derived from values fixed by their respective
operations (`table[255]` for AND and `table[0]` for OR), then verified against all
256 entries before any rewrite is allowed. A near match therefore remains a
table rather than being reconstructed from a heuristic sample.

Generated `.lut.*` objects are deliberately excluded so O0332 and O0333 do not
immediately undo each other. The table is removed only after a whole-object proof
has accounted for every use as an eligible indexed load and the address does not
escape; the rewrite therefore does not have a partial-mutation refusal path.

## Applies to

```basic
DIM identity?(0 TO 255)
FOR i% = 0 TO 255 : identity?(i%) = i% : NEXT
PRINT identity?(n??)
```

For a byte-bounded `n`, the load can become `n` directly and the table vanishes.

Likewise, a table containing `index AND &H5A` or `index OR &HA5` can become one
bitwise IR operation and release the 256-byte object.

## Implemented v2 — specification

**Must:** Preserve exact fixed-width integer results at every eligible load; prove
all references before mutating anything. Recognize constant, identity, masks,
add, subtraction from a constant, fixed logical shifts, multiply, affine and
monic quadratic forms. Verify every element, not just the samples used to derive
coefficients. All arithmetic is modulo the element width.

**Must:** Accept 8- and 16-bit integer elements, at most 4096 elements and 8192
bytes, with a proven nonnegative index strictly below the element count. A
materialized wider initializer is a little-endian byte blob. Preserve exact load
type metadata; reject unsafe signed reinterpretation. Exclude generated
`.lut.*` objects, runtime cells, escaped addresses and opaque inline assembly.

**Must:** Recognize a canonical SSA initializer loop with one indexed store, a
zero-based unit-step counter, exact full trip count and no alternative entry or
early exit. Evaluate its pure integer expression for each index; accept only
when every read is in the same function and dominated by the loop exit edge.
Remove the store and table only after proving all loads can be replaced; retain
counter/control behavior for subsequent ordinary cleanup. Reject other writes,
unsupported expressions or control flow.

**Must:** Consult the target cost model for nontrivial formulas. Preserve the
original inexpensive forms on the default conservative target; reject
multiply-heavy expressions on early CPUs unless explicitly optimizing for size
and the static data saving pays for code growth. Hosted targets may use their
cheaper multiplication budget. No new dependencies.

**Should:** Exercise exact results for every index, single-entry near misses,
out-of-bounds indices, target disagreements, wider domains, initializer
dominance, and mutable/escaping tables. Verify IR after each accepted rewrite.

**Could:** Recognize additional exact formulas when justified by the same budget.

**Won't:** Approximate functions, speculate about memory aliases, or infer
floating-point formulas, noncanonical initialization or unbounded domains.

### Observable behavior

- Given an exact formula and a profitable target, when optimizing, then all
  eligible loads become equivalent integer expressions and the table disappears.
- Given a single differing entry or an unprofitable target, when optimizing,
  then the original table and loads remain unchanged.
- Given a full pure initialization loop followed by bounded reads, when
  optimizing, then the table and initialization store disappear while other
  observable loop effects remain.
- Given an incomplete initialization, an unproven index or an escaping address,
  when optimizing, then the table remains unchanged.

Reference: [LLVM Language Reference — integer arithmetic and GEP](https://llvm.org/docs/LangRef.html).
Formula recovery is derived independently using modular arithmetic and exhaustive
verification; no external implementation code is reused.
