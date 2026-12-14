# O0023 — Dead global / data tree-shaking

| | |
|---|---|
| **Status** | 🟡 Partial — the native build drops a global only when no emitted code references it; `GlobalDce`'s global sweep runs only on the C/LLVM path |
| **Stage** | IR middle end (module passes) + data layout at emission |
| **Source** | `Ir/Passes/LocalizeGlobals.cs` (a write-first global used by one procedure becomes a local), then `Mem2Reg`/`Dce`; `CodeGen/CodeGenerator.cs` — `SlotOf`, `EmitDataArea` (a data slot exists only once code references it); `Ir/Passes/GlobalDce.cs` with `removeGlobals` (C/LLVM path only) |
| **Gate** | `--optimize` |
| **Related** | [O0022](O0022-dead-procedure-elimination.md), [O0002](O0002-dead-code-elimination.md), [P0003](P0003-bss.md) |

## What it is

The DATA dimension of the tree-shaker. A module global that no code ever
**reads** is dead: its data slot contributes nothing, and so does every pure
store to it.

The optimized whole-module sweep removes ordinary scalar source globals
whose remaining uses are exclusively direct stores. It erases the stores,
then runs ordinary instruction DCE on the affected functions so that unused
address calculations and pure producers disappear, while calls, traps and
other observable effects remain. It repeats procedure elimination and the
global-store sweep until neither changes the module. Native emission keeps
special name-resolved global metadata (DATA, runtime and descriptor cells);
ordinary source slots are allocated only on reference. Hosted emission
also sweeps unused global definitions.

The existing `LocalizeGlobals` / `Mem2Reg` / `Dce` route remains useful for
write-first globals local to a single procedure, including ones with reads.

## Requirements (MoSCoW)

- **Must:** eliminate direct stores to private numeric scalar source globals
  that have no remaining read or escaping address, including stores in
  multiple procedures; repeat with procedure DCE until stable.
- **Must:** preserve effectful or trapping right-hand sides, live loads,
  escaping addresses, runtime/descriptor cells and opaque assembly or
  error-handler observations. Do not apply the new sweep to partially lowered
  modules or native units with external callers.
- **Must:** keep unoptimized behavior and output unchanged, and preserve
  observable output in both optimization modes for every dialect.
- **Should:** retain native special global metadata and use the existing
  lazy slot allocation rather than duplicating target layout logic.
- **Could:** extend the proof to indexed aggregates in a separate pass.
- **Won't:** infer that arbitrary pointer aliases or externally observable
  storage are dead.

## Behavioral acceptance

- Given a scalar written by multiple reachable procedures and never read,
  when optimized, then all its stores and its emitted storage disappear.
- Given a dead global holding the only reference to a procedure, when the
  store disappears, then the procedure and any newly dead data disappear.
- Given a read in an unreachable procedure, when that procedure is removed,
  then its otherwise write-only global becomes eligible.
- Given a live read, an escaped address, a special cell or opaque code,
  when optimized, then its potentially observable stores remain.
- Given an effectful RHS, when its destination is dead, then the effect
  still executes.
- Given a portable BASIC program, when executed with either optimizer mode,
  then both outputs match the expected output for every dialect.

Algorithm reference: [LLVM globalopt and globaldce](https://llvm.org/docs/Passes.html).
The implementation extends the existing in-repository sweep; no external
implementation code or dependencies are imported.

## Sample

```basic
DIM SHARED counter%     ' read below -> live
DIM debugFlag%          ' only ever written -> dead
DIM hook&               ' holds a CODEPTR nothing calls -> dead

SUB Handler
  PRINT "handler"
END SUB

debugFlag% = 1
hook& = CODEPTR32(Handler)
counter% = counter% + 1
PRINT counter%
```

## Without the optimizer

```
Data
  3C98    2  counter
  3C9A    2  debugFlag
  3C9C    4  hook
Procedures
  0A12  Handler
```

plus the two stores in the code stream.

## With the optimizer

```
Data
  3C98    2  counter
```

`debugFlag%` and `hook&` lose their slots and their stores; `hook&` was the only
reference to `Handler`, so the cascade takes the procedure body too
([O0022](O0022-dead-procedure-elimination.md)). The result follows from the common module fixpoint.

## Equivalent BASIC

```basic
DIM SHARED counter%
counter% = counter% + 1
PRINT counter%
```

## Why it is safe

A global keeps its slot and its stores while any emitted instruction still
references it, so nothing is dropped on a guess. `LocalizeGlobals` declines:

- a global whose address is used other than by a direct load or store (an
  address handed to a call, stored, or indexed into);
- a runtime (`rt_`) cell, an array or any other multi-slot global;
- a global used by more than one procedure, or by a recursive, error-handling
  or inline-assembly procedure;
- a global its procedure may read before writing, since a global keeps its value
  between calls and a local does not.

The module sweep is deliberately limited to ordinary scalar numeric source
storage with enumerable, direct stores. It declines opaque or incomplete
modules, and never treats special runtime or descriptor storage as a dead
source variable. Removing a store does not remove a trapping or effectful
right-hand side. Unoptimized, the module sweep does not run.
