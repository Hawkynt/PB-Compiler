# O0118 — Loop dead-store elimination

| | |
|---|---|
| **Status** | ✅ Implemented — fixed-address integer stores with guarded exit flushing |
| **Stage** | SSA mid-end |
| **Source** | `Ir/Passes/LoopDeadStoreElimination.cs` |
| **Verified by** | `LoopDeadStoreEliminationTests`, `IrPassManagerTests` |
| **Related** | [O0002](O0002-dead-code-elimination.md), [O0048](O0048-ir-dead-store-elimination.md), [O0060](O0060-memory-ssa.md) |

## The idea

A store that the **next iteration** overwrites before anyone reads it is dead in
every iteration but the last. When only the final value can be observed, the
store sinks out of the loop and happens once.

The classic case is a scalar written each pass and used only after the loop —
which is also exactly the shape that keeps a value out of a register today.

## Applies to

```basic
DIM i%, last%, a%(0 TO 999)
FOR i% = 0 TO 999
  last% = a%(i%)             ' overwritten next iteration
NEXT
PRINT last%
```

## Before optimization

1 000 stores to `last%`, 999 of them dead.

## After optimization

```basic
FOR i% = 0 TO 999
  ' nothing
NEXT
last% = a%(999)              ' the only value that can be observed
```

More usefully, in the common accumulate shape the store stays in a register for
the whole loop and is flushed once — which is what
[O0005](O0005-register-residency.md) already achieves for the shapes it
recognizes, by a different route.

## What it needs

- Loop-carried liveness: the store is dead only if the variable is **not read**
  anywhere in the loop after the store (including through a call or an alias),
  and not read on any exit path taken before the last iteration.
- Memory stores (array elements) use the width-aware alias and pointer facts from
  [O0060](O0060-memory-ssa.md); direct non-escaping scalars are already promoted by Mem2Reg.
- `EXIT FOR`, `GOTO` out of the loop and error handlers all create exit paths
  where an intermediate value *is* observable.

## Implementation contract

- **Must:** sink an ordinary fixed-address integer store whose execution dominates the back edge,
  provided no other instruction can observe or overwrite the location and all exits are accounted for.
  Carry the actual last stored SSA value, not a recomputed expression.
- **Must:** preserve zero-trip behavior; a pre-tested loop needs a proven positive count or a guarded
  exit store. A store dominating the exit can use its value directly.
- **Must:** decline unknown/overlapping addresses, opaque calls, traps, device accesses, hidden control
  flow, and non-dedicated or multiple exits. Use the existing loop, dominator, pointer and effect facts.
- **Should:** accept proven in-bounds constant offsets within ordinary global or frame objects.
- **Could:** support multiple conditional definitions, additional exits and floating/handle storage.
- **Won't:** speculate a memory access, change the trip count, or recompute a potentially trapping RHS.

### Observable behavior (Given / When / Then)

- Given an unconditional loop-carried store and a dedicated exit, when optimized, then only the final
  value is stored outside the loop and the IR verifies.
- Given a loop that may execute zero times, when optimized, then the original location is unchanged
  on that path.
- Given an overlapping read, another possibly aliasing write, an opaque call, or an early exit,
  when optimized, then the original store remains.
- Given optimization disabled, when compiled, then the optimization is not scheduled.

Reference: [LLVM LICM, scalar promotion](https://llvm.org/docs/Passes.html#licm-loop-invariant-code-motion).
The implementation uses repository IR contracts rather than importing LLVM code (Apache-2.0 with
LLVM exceptions).

The pass uses the natural-loop forest, dominance, fixed object identity and typed alias queries.
For a pre-tested loop, the header carries a last-value phi and an executed phi, and the dedicated
exit is split into a guard and a flush. For a store that dominates the exit, the store simply moves
to the beginning of that exit after its phis. No RHS is moved or duplicated. Both optimizer
objectives schedule the pass after LICM; faithful legalization does not schedule it.
