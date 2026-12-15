# O0288 — Allocation sinking

| | |
|---|---|
| **Status** | 🟡 Partial — string-literal allocations used only by one no-else `IF` arm sink with their cleanup; general allocation/CFG sinking remains planned |
| **Stage** | Mid-end |
| **IR** | 🟡 `Ir/Passes/AllocationSinking.cs` — registered as `allocsink` in `IrPassManager.Standard()` |
| **Related** | [O0253](O0253-store-sinking.md), [O0286](O0286-allocation-elimination.md), [O0105](O0105-hot-cold-splitting.md) |

## The idea

An allocation performed unconditionally but used only on a rare path should
happen **on that path**. The common execution then pays nothing.

## Applies to

```basic
DIM msg$, err%
msg$ = "operation failed: code "     ' allocated every call
IF err% THEN PRINT msg$; err%        ' used almost never
```

## Implemented slice

`AllocationSinking` recognizes the IR shape produced by that no-else `IF` after
`mem2reg`: an `rt_str_const` result is read only in one immediate successor, the
successor is entered only from the allocating block, and its owned handle is
freed immediately at the join. The allocator and that matching `rt_str_free`
move into the arm together.

The pass deliberately refuses to cross calls, loads, stores, trapping division
or arbitrary control flow. The one call it may cross is `rt_str_free(null)`,
because the string runtime defines freeing the zero handle as a no-op; this is
the bookkeeping emitted by the first assignment to a zero-initialized BASIC
string variable. The destination must have one predecessor and branch directly
to the other arm's join, which keeps the allocation singly executed and avoids
phi-edge dominance repair.

This is the same conservative control-flow-sinking principle used by LLVM's
`sink` pass and MLIR's `control-flow-sink`: move work into a successor/conditional
region only when paths that do not need the result can avoid it. The implementation
here is independent and adds PB-specific ownership and heap-order restrictions.

## What it needs

- Dominance: the allocation must be dead on every path that does not reach the
  use, and the sunk position must dominate all uses.
- No observable difference in **allocation order** — which matters here because a
  heap compaction is observable through `FRE()` and through the topmost-block
  test that the in-place append paths rely on
  ([O0208](O0208-inplace-literal-append.md)). Moving an allocation can therefore
  change which appends stay in place, so the pass must be measured, not just
  proven.

## Still planned

- General dominator/post-dominator based sinking into deeper regions and full
  diamonds, including phi repair where a result legitimately crosses a join.
- Other allocation families (dynamic arrays and string-producing routines whose
  arguments have ownership/consumption semantics) after their heap effects are
  explicit enough to prove safe movement.
- A whole-program heap-observer model for `FRE()` and the topmost-block tests used
  by in-place string growth, so wider movement can be justified rather than
  inferred from a local CFG alone.

## Extended CFG contract

### Requirements (MoSCoW)

- **Must:** use dominance and post-dominance to identify a conditional, single-execution
  allocation region; all paths from the original allocation to cleanup must be
  acyclic, and no outside edge may enter the region or its cleanup.
- **Must:** sink only when all non-cleanup uses are dominated by the destination
  (phi uses are on incoming edges), and there is a path that skips it. Preserve
  every heap operation on paths that enter the destination.
- **Must:** reject calls, memory accesses, trapping operations, indirect branches
  and hidden entries on paths crossed by allocation movement or on bypass paths.
  The null string free remains an explicit exception.
- **Must:** retain a cleanup at the join when several paths carry the allocation;
  for strings, a new SSA phi carries the owned handle on allocating paths and
  null on bypass paths. Where a single allocating predecessor exists, move the
  cleanup there without adding a phi. Never free a null array handle.
- **Must:** keep observable heap queries, in-place growth, and opaque operations
  as barriers; inspect other functions in the available module as well.
- **Should:** accept scalar-only string constructors (CHR$, SPACE$, STRING$ with
  a numeric fill) and matching dynamic-array allocation/release pairs whose
  byte/element count is identical and whose pointer does not escape.
- **Should:** sink the consuming substring producers when the consumed argument
  is a fresh, uniquely used owned handle. On bypass paths release that handle
  at the original cleanup; on allocating paths the producer consumes it as before.
- **Could:** extend compensation to length-growing producers once their
  allocation failure semantics are proven.
- **Won't:** speculate allocation across a loop, arbitrary call, hidden control
  transfer, or a potentially observable heap operation.

### Observable behavior

- Given a nested conditional or a diamond with a scalar-only bypass, when all
  readers are confined to the allocating region, then only that region allocates.
- Given multiple allocating incoming edges at cleanup, when a string allocation
  sinks, then cleanup receives the original handle on those edges and null on
  paths that bypass allocation, and the SSA verifier accepts the result.
- Given an observable operation on a bypass, a trapping operation before the
  destination, a cyclic region, or a reader outside the proposed destination,
  when sinking is attempted, then the original placement is retained.
- Given a matched scalar string constructor or array allocation/release pair,
  when the same lifetime proof holds, then the pair can sink without changing
  its arguments or introducing an invalid release.
- Given a consuming substring with a fresh uniquely used input, when sinking,
  then the producer consumes that input on the taken path and a separate
  conditional cleanup releases it on the bypass path.
- Given a heap observer in another available function, when sinking is attempted,
  then the allocation is retained.

The general control-flow principle is described by
[LLVM code sinking](https://llvm.org/docs/Passes.html#sink-code-sinking)
and [MLIR control-flow-sink](https://mlir.llvm.org/docs/Passes/).
The implementation is independent; no external source is copied. PB's heap
and ownership contracts are specified by its own runtime and `IrEffects`.

Resource exhaustion and direct-emitter/foreign heap observers are not modeled
by the existing literal-sinking contract. Do not mark the optimization complete
until those limits and the remaining consuming-argument ownership cases have been resolved and the
dialect oracle matrix has been verified.
