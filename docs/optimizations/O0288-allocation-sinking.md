# O0288 — Allocation sinking

| | |
|---|---|
| **Status** | 🟡 Partial — acyclic conditional regions, cleanup phis, selected string and array lifetimes; complete heap/failure semantics remain planned |
| **Stage** | Mid-end |
| **IR** | 🟡 `Ir/Passes/AllocationSinking.cs` — registered as `allocsink` in `IrPassManager.Standard()` |
| **Regression tests** | `O0288MiddleEndTests`, `O0288RegionTests` |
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

The pass recognizes single-entry, acyclic regions between the allocation and
its matching cleanup. It chooses the deepest conditional destination dominating
the allocation's non-cleanup readers, provided bypass and crossed paths
contain only non-trapping scalar work (including the explicit null-free
exception). It either moves the cleanup to the unique allocating exit or
threads the handle through SSA phis with null on paths that bypass allocation.

The runtime entries accepted are literal/duplicate/CHR$/SPACE$/numeric
STRING$ construction; LEFT$/RIGHT$/MID$ with a unique, freshly allocated owned
input; and the conventional array allocators with matching release and
byte/element counts. Array addresses must remain confined to explicit memory
accesses in the allocating region, without another heap operation (the DOS
array heap is a bump allocator). Release on every boundary edge leaving the
allocating region, splitting mixed-successor edges and renaming successor phi
predecessors as necessary. The shared suffix up to original cleanup must be
transparent. Borrowed string handles may pass through mixed joins when each incoming
edge carrying the original handle is dominated by the new allocation. All
transitive readers must remain before the original cleanup; only non-consuming
length/character queries may read an alias outside the allocating region.

The whole program is screened for source-level `FRE` references before
lowering can replace them with advisory constants, opaque calls and bodies,
explicit `rt_ems_fre` queries, and current or potential in-place growth/heap
reservation operations. A DOS compilation unit or externally linked program
cannot claim a closed heap; it disables sinking. If the DOS selector later
leaves any source body to the direct emitter after sinking, re-run routing
with sinking disabled. An array release never receives null.

## Still planned

- Escaping/consuming phi-carried handle uses and cyclic regions.
- Length-growing consuming string producers and other array families, after
  their ownership, release and failure contracts can be proven.
- More precise heap-demand proofs for allocating loops, recursion, dynamic sizes,
  custom `$STRING` limits and non-DOS heaps.
- Verification against the oracle for every dialect and both optimizer modes.

## Allocation failure contract

Sinking is only legal if the closed DOS program cannot exhaust either heap or
the descriptor table, even on the original path. Sum a conservative bound on
all allocation calls (including transitive callees and mutually exclusive
arms), counting each byte and descriptor even if freed. Reject allocating
cycles, recursion, unbounded sizes and unmodeled allocation effects. The
ordinary DOS limits are 32750 bytes per string, 511 non-null descriptors, and
65520 bytes per heap; each string has a four-byte header. Custom `$STRING`
limits and non-DOS/linked heap configurations decline this proof. A bounded
`REPEAT# O0288 — Allocation sinking

| | |
|---|---|
| **Status** | 🟡 Partial — acyclic conditional regions, cleanup phis, selected string and array lifetimes; complete heap/failure semantics remain planned |
| **Stage** | Mid-end |
| **IR** | 🟡 `Ir/Passes/AllocationSinking.cs` — registered as `allocsink` in `IrPassManager.Standard()` |
| **Regression tests** | `O0288MiddleEndTests`, `O0288RegionTests` |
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

The pass recognizes single-entry, acyclic regions between the allocation and
its matching cleanup. It chooses the deepest conditional destination dominating
the allocation's non-cleanup readers, provided bypass and crossed paths
contain only non-trapping scalar work (including the explicit null-free
exception). It either moves the cleanup to the unique allocating exit or
threads the handle through SSA phis with null on paths that bypass allocation.

The runtime entries accepted are literal/duplicate/CHR$/SPACE$/numeric
STRING$ construction; LEFT$/RIGHT$/MID$ with a unique, freshly allocated owned
input; and the conventional array allocators with matching release and
byte/element counts. Array addresses must remain confined to explicit memory
accesses in the allocating region, without another heap operation (the DOS
array heap is a bump allocator). Release on every boundary edge leaving the
allocating region, splitting mixed-successor edges and renaming successor phi
predecessors as necessary. The shared suffix up to original cleanup must be
transparent. Borrowed string handles may pass through mixed joins when each incoming
edge carrying the original handle is dominated by the new allocation. All
transitive readers must remain before the original cleanup; only non-consuming
length/character queries may read an alias outside the allocating region.

The whole program is screened for source-level `FRE` references before
lowering can replace them with advisory constants, opaque calls and bodies,
explicit `rt_ems_fre` queries, and current or potential in-place growth/heap
reservation operations. A DOS compilation unit or externally linked program
cannot claim a closed heap; it disables sinking. If the DOS selector later
leaves any source body to the direct emitter after sinking, re-run routing
with sinking disabled. An array release never receives null.

## Still planned

- Escaping/consuming phi-carried handle uses and cyclic regions.
- Length-growing consuming string producers and other array families, after
  their ownership, release and failure contracts can be proven.
- More precise heap-demand proofs for allocating loops, recursion, dynamic sizes,
  custom `$STRING` limits and non-DOS heaps.
- Verification against the oracle for every dialect and both optimizer modes.

 may consume a fresh uniquely used input with the same bypass
compensation as a substring, using its actual count-first runtime ABI.

## Extended CFG contract

### Requirements (MoSCoW)

- **Must:** use dominance and post-dominance to identify a conditional, single-execution
  allocation region; all paths from the original allocation to cleanup must be
  acyclic, and no outside edge may enter the region or its cleanup.
- **Must:** sink only when all non-cleanup uses are dominated by the destination
  and there is a path that skips it. Phi-carried borrowed string readers are supported when each edge carrying
  the allocation is dominated by the destination, even at mixed joins;
  consuming or escaping aliases are rejected. Direct consuming readers are
  not permitted alongside an explicit release. The pass repairs SSA for cleanup values. Preserve
  every heap operation on paths that enter the destination.
- **Must:** reject calls, memory accesses, trapping operations, indirect branches
  and hidden entries on paths crossed by allocation movement or on bypass paths.
  The null string free remains an explicit exception.
- **Must:** retain a cleanup at the join when several paths carry the allocation;
  for strings, a new SSA phi carries the owned handle on allocating paths and
  null on bypass paths. Where a single allocating predecessor exists, move the
  cleanup there without adding a phi. For arrays, release on each exit from the allocating region, including
  mixed-successor edges; never free a null array handle. Repair existing scalar
  phis after edge splitting and recompute CFG analyses before further moves.
- **Must:** keep observable heap queries, in-place growth, and opaque operations
  as barriers; inspect other functions in the available module as well. Preserve
  the source-level `FRE` fact across lowering and disable sinking for open DOS
  heap boundaries and hybrid routing.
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
- Given multiple array-allocating exits, including a conditional edge into a
  mixed join, when sinking, then each allocating exit releases the identical
  array once, bypasses never release it, and existing phis keep their values.
- Given a phi of string handles wholly inside the allocating region, when all
  transitive readers borrow the handle, then sinking preserves those reads;
  if an alias is consumed or escapes, retain the original placement. Given a
  mixed join selecting the handle on the allocating edge and a different value
  on the bypass, retain the original phi and conditional cleanup. Given a
  consuming LEN and a separate free, decline rather than risking a second free.
- Given a consuming substring with a fresh uniquely used input, when sinking,
  then the producer consumes that input on the taken path and a separate
  conditional cleanup releases it on the bypass path.
- Given a heap observer in another available function, a source `FRE` replaced
  by a constant during lowering, or a backend unable to claim a closed heap,
  when sinking is attempted, then the allocation is retained.

The general control-flow principle is described by
[LLVM code sinking](https://llvm.org/docs/Passes.html#sink-code-sinking)
and [MLIR control-flow-sink](https://mlir.llvm.org/docs/Passes/).
The implementation is independent; no external source is copied. PB's heap
and ownership contracts are specified by its own runtime and `IrEffects`.

Resource exhaustion requires a positive bounded-demand proof; unknown or
unbounded demand is not assumed to be safe. Do not mark the optimization complete
until those limits and the remaining consuming-argument ownership cases have been resolved and the
dialect oracle matrix has been verified.
