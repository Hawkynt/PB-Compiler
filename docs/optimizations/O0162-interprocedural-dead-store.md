# O0162 — Interprocedural dead-store elimination

| | |
|---|---|
| **Status** | ✅ Implemented on the IR path |
| **Source** | `Ir/Passes/InterproceduralDeadStoreElim.cs` (`ip-dead-store`) |
| **Verified by** | `InterproceduralDeadStoreTests`, `SelfDifferentialTests`, `tests/diff/IPDSE.BAS` |
| **Stage** | Whole-program analysis |
| **Related** | [O0002](O0002-dead-code-elimination.md), [O0023](O0023-dead-global-elimination.md), [O0161](O0161-function-summaries.md) |

## The idea

A store is dead if nothing reads it before it is overwritten — a question that
today stops at the procedure boundary. With mod/ref summaries
([O0161](O0161-function-summaries.md)) it can be answered across calls:

- a store to a global that **every** reachable callee overwrites before reading
  is dead;
- a store into a `BYREF` argument slot that the callee never reads is dead;
- an argument evaluated only to be ignored need not be evaluated
  ([O0069](O0069-dead-parameter-elimination.md)).

## Applies to

```basic
DIM SHARED buffer%

SUB Reset
  buffer% = 0                 ' overwrites unconditionally, reads nothing first
END SUB

buffer% = ComputeExpensive%   ' dead: Reset overwrites it before any read
CALL Reset
PRINT buffer%
```

## Implementation

`Reset`'s location-specific summary proves that it overwrites `buffer%` before reading it, so the earlier
store is dead — and if `ComputeExpensive%` is pure, its call dies too
([O0166](O0166-dead-call-result-elimination.md)).

## Legality dependencies

- [O0161](O0161-function-summaries.md), and specifically the *must-write*
  (not merely may-write) part of mod/ref, which is the stronger and rarer fact.
- The same trap guard [O0023](O0023-dead-global-elimination.md) uses: a store
  whose right-hand side could raise Error 6/9/11 under `$ERROR` may not be
  dropped, because the trap is observable.

## Acceptance contract

- **Must:** given an ordinary store to a known in-bounds global or frame byte
  range, when a subsequent direct call guarantees a complete overwrite on
  every path before any possible observation, remove the earlier store.
- **Must:** map BYREF formals to actual pointer identities, including constant
  offsets; never assume distinct BYREF parameters are disjoint.
- **Must:** preserve stores when any path reads the old bytes, returns without
  overwriting (unless a subsequent proven overwrite kills them), or encounters
  unknown effects, traps, indirect control flow or an unproven cycle.
- **Must:** retain the evaluation of a removed store's operands when their
  effects are observable; ordinary DCE and O0166 handle unused pure producers.
- **Must:** an ignored BYREF temporary may lose its initialization only when
  its storage cannot be observed elsewhere. An unread formal alone does not
  prove a source variable dead after the call.
- **Should:** follow nested direct calls and intersect facts at branches;
  decline conservatively when the proof budget is exhausted.
- **Could:** use more precise range and termination facts in later passes.
- **Won't:** change calling conventions, infer no-alias for arbitrary pointers,
  optimize volatile/device memory or remove code under an armed error handler.

The pass queries a location-specific must-overwrite summary at the call site:
the incoming bytes are either killed on every path, may survive without an
observation, or may be observed. May-write alone is insufficient. The implementation searches forward from the store through caller and callee CFGs
with bounded proof work. It runs only in the optimizing module pipeline.
Reference: [LLVM MemorySSA](https://llvm.org/docs/MemorySSA.html), for the
general alias-aware clobber/use distinction; implementation is independent.
