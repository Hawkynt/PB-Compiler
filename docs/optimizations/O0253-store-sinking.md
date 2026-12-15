# O0253 — Store sinking

| | |
|---|---|
| **Status** | ✅ Implemented — proven ordinary RAM stores, unconditional joins and dominated dedicated loop exits |
| **Stage** | Mid-end / scheduler |
| **Source** | `Ir/Passes/StoreSinking.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Verified by** | `StoreSinkingTests`, `IrPassManagerTests`, `BackendDialectDifferentialTests`, `IrPassObservableEquivalenceTests` |
| **Related** | [O0140](O0140-load-store-motion.md), [O0118](O0118-loop-dead-store-elimination.md), [O0060](O0060-memory-ssa.md) |
| **Split from** | [O0140](O0140-load-store-motion.md) |

## The idea

Move a store **later** — past independent work, out of a conditional, or out of
a loop — so it does not stall the instructions behind it and, in the loop case,
happens once instead of every iteration.

Sinking a store out of a branch also merges two stores into one at the join,
which is the store counterpart of if-conversion.

## Applies to

```basic
DIM i%, acc%, a%(0 TO 99)
FOR i% = 0 TO 99
  acc% = acc% + a%(i%)       ' the store to acc% only matters after the loop
NEXT
```

## What it needs

- **Alias analysis** ([O0171](O0171-alias-analysis.md)): nothing between the
  original and the sunk position may read the location.
- Every **exit path** must see the value — an `EXIT FOR`, a `GOTO` out, or an
  error handler makes the intermediate state observable, which is why register
  residency ([O0005](O0005-register-residency.md)) flushes on every exit and this
  pass must do the same.

## Legality and behavior

Must:
- Given a store to a proven in-bounds ordinary integer RAM location, when
  independent non-trapping computation or a proven disjoint ordinary load
  follows, then defer the store until the first barrier, preserving store order.
- Given a join with two or more unconditional predecessors, when every incoming
  edge ends in a store to the same location and of the same type, then replace
  the stores with one at the join, merging differing values with an SSA phi.
  The address must be available at the join or reconstructible from the common
  object and proven constant byte offset; no extra path may execute the store.
- Given a natural loop with a non-escaping frame location, when one store
  dominates every exit and its address is loop invariant, and the rest of the
  loop cannot observe or overwrite it or trap, then emit the final value at
  each dedicated exit. A loop with a bypass or an exit not dominated by the
  store must retain the original store.
- Given an unknown address, an overlapping read, a call, a device access,
  an error handler, inline assembly or a potentially trapping instruction,
  preserve the original ordering wherever independence is not established.
- Enable the pass in the optimizing middle end, not faithful legalization.
  Preserve CFG topology, invalidate memory/value analyses, and converge.

Should: reuse existing pointer identity, escape, alias, dominance, loop and
effect analyses. The ordinary scalar accumulator case remains covered by
Mem2Reg (and native register residency).

Could: extend to more complex loop-carried memory recurrences, conditional
exit edges requiring splitting, or dynamic addresses with a future safety proof.

Won't: speculate stores, introduce new memory accesses on bypass paths,
move device writes, or change error/IO ordering.

Reference model: [LLVM pass documentation](https://llvm.org/docs/Passes.html)
(code sinking, CFG simplification and loop scalar promotion). Independent
implementation using the existing PB IR; no external source or dependency.
