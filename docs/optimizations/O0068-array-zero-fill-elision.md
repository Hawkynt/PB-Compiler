# O0068 — Array zero-fill elision

| | |
|---|---|
| **Status** | ✅ Implemented — private fixed-size frame and dynamic buffers, canonical runtime-bound fill |
| **Stage** | Early IR analysis + native allocation/frame selection |
| **Source** | `Ir/Passes/ArrayZeroFillElision.cs`, `Ir/Analysis/ArrayCoverageProof.cs`, `Ir/Analysis/IrSlotInitialization.cs`, `Backend/InstructionSelector.cs` |
| **Gate** | Optimizing pipeline; native frame zero-start selection |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/ArrayZeroFillElisionTests.cs`, `PowerBasic.Compiler.Tests/Backend/BackendDialectDifferentialTests.cs` |
| **Related** | [O0019](O0019-zero-elision.md), [O0016](O0016-value-fact-analysis.md), [O0020](O0020-idiom-replacement.md) |

## Contract

PB supplies zero-initialized array storage. Initialization is dead only if
every byte is overwritten before any operation can observe it, on every
possible execution reaching an observation. Eliding a fill must not change
allocation, array bounds, loop execution, error behavior or emitted output.

```basic
DIM a%(0 TO 9999), i%
FOR i% = 0 TO 9999
  a%(i%) = i%
NEXT
PRINT a%(500)
```

This saves the redundant 20 KB of writes when the array occupies a native
stack frame; the corresponding dynamic array uses `rt_arr_alloc_nz` rather
than `rt_arr_alloc`. Shared/static-duration data and loader-initialized
storage are not per-invocation frame allocations.

## Requirements (MoSCoW)

- **Must:** preserve ordinary zero initialization under optimization off and
  whenever coverage or absence of observation cannot be proved. Reject
  handlers, inline assembly, escaped addresses, unknown aliasing, partial
  writes and unproved control flow. Do not elide string-handle initialization.
- **Must:** retain the existing symbolic rank-1 ascending full-fill proof for
  dynamic bounds; support fixed-size numeric frame arrays and fixed-size
  dynamic buffers.
- **Must:** recognize complete coverage from both ends, complementary strides,
  intervening scalar work and guarded paths when coverage is provable.
  A path that observes an unwritten byte must keep the original fill.
- **Should:** bound analysis cost independently of the source's loop trip count;
  exceeding the proof budget is not a reason to change program semantics.
- **Could:** widen the symbolic proof to additional runtime-dependent index
  expressions, or improve the frame emitter's contiguous zero-range heuristic.
- **Won't:** change PRESERVE, pointer/string allocators, external storage,
  or introduce a new optimizer dependency.

## Observable behavior (Given / When / Then)

| Given | When | Then |
|---|---|---|
| Dynamic numeric array and immediate full unit-stride FOR | optimized | use the no-zero allocator |
| Constant-size numeric frame array and full fill | optimized | the slot does not require frame zeroing |
| Constant-size array filled from both ends or by complementary strides | optimized | no allocation zero-fill is required |
| Scalar work before a complete fill or branches whose paths cover the buffer | optimized | elide only when all paths are safe |
| Skipped, partial, aliasing or self-reading fill, string array, handler or inline assembly | optimized | preserve zeroing |
| Any array | optimization disabled | preserve faithful allocation/frame initialization |

## Proof and integration

Analyze before mem2reg and loop transforms lose the lowered loop shape.
For fixed sizes, use bounded path-sensitive coverage of the actual byte
offsets and full-width stores. Integer control and offsets must be known;
unknown branches require proof on both successors. Stop a path once the
whole buffer is covered; a private buffer that returns without observation
is also safe. Calls, unknown indirect accesses and address escapes before
coverage conservatively end the proof. A failed or exhausted proof changes
nothing. Do not infer safety from a write's mere presence in a loop.

For runtime sizes retain the canonical symbolic FOR proof: explicit matching
bounds, invariant counter/limit/descriptor inputs, one full-width element
store per iteration, no calls, no read of the buffer, and no bypassing the
write. Never infer that a partial element write covers its entire stride.

The dynamic allocation rewrite changes only the callee. The static proof
feeds the existing native frame initialization decision; no new allocator
or dependency is required. The native emitter may still zero a proven
slot when it falls inside a single contiguous region needed by other slots.
IR/hosted targets retain their own storage-initialization policy.

Reference: [LLVM MemorySSA](https://www.llvm.org/docs/MemorySSA.html)
describes the memory dominance/observation model. This implementation uses
the repository's own IR and constant evaluator; no external code is reused.
