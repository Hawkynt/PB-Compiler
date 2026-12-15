# O0290 — Temporary reuse across loop iterations

| | |
|---|---|
| **Status** | 🟡 Partial — fixed-size numeric array lifetimes and invariant borrowed string temporaries in straight-line counted loops; `StringByteRead` removes one-character substring temporaries; changing-length strings remain open |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/LoopTemporaryReuse.cs` (`looptemp-reuse`); `Ir/Passes/StringByteRead.cs` (`strbyte`) |
| **Tests** | `PowerBasic.Compiler.Tests/Ir/O0290LoopTemporaryReuseTests.cs` |
| **Related** | [O0068](O0068-array-zero-fill-elision.md), [O0286](O0286-allocation-elimination.md), [O0009](O0009-string-temp-economy.md), [O0329](O0329-array-contraction.md) |

## The idea

A temporary allocated and freed inside a loop body is allocated and freed **once
per iteration**. If its size is stable, the storage can be allocated once before
the loop and reused — turning N allocations into one.

This is the general form of what [O0208](O0208-inplace-literal-append.md)
achieves for the specific self-append shape.

## Implemented slices

`LoopTemporaryReuse` handles fixed-size numeric dynamic-array heap temporaries in
a canonical counted loop. It moves the loop's single `rt_arr_alloc(bytes)` to the
preheader and the matching `rt_arr_free(ptr, bytes)` to the exit when all of the
following are proven:

- the byte count is a positive compile-time constant and the loop executes more
  than once; explicit REDIM extent arithmetic is evaluated with the shared IR
  constant-folding semantics even though O0290 runs before ordinary InstCombine;
- the iteration follows a single-entry straight-line work path (including PB's
  separate `for.inc` latch when present), and the allocation and free may occupy
  different blocks; work in a preceding block must be limited to phi selection
  and branching;
- the allocation address and all derived GEPs stay inside the allocation/free
  lifetime and are used only for direct loads/stores;
- the work block contains no other calls, so no other allocation can get above
  this block in PB's topmost-only bump allocator and no callee can observe its address;
- every load from the buffer is covered by stores from the **current** iteration,
  including stores in earlier blocks on that same work path.
  This last proof preserves `rt_arr_alloc`'s zero-fill semantics: bytes left by a
  previous iteration can never become newly observable;
- the header contains only phi selection, the counted-loop comparison and branch,
  so moving allocation ahead of it cannot reorder an independent trap/error ahead
  of a possible out-of-memory failure.

The pass runs after `mem2reg` and the O0320–O0329 data-layout transforms, but
before [O0308](O0308-speculative-overflow-elimination.md)'s loop versioning and
before loop unrolling. That ordering exposes descriptor-held allocation results
as SSA values while keeping the original one-allocation loop lifetime intact:
both of the later passes duplicate the loop body, and a cloned lifetime is no
longer the single alloc/free pair this proof needs.

For strings, `LoopTemporaryReuse` also retains one owned immutable handle from
`CHR# O0290 — Temporary reuse across loop iterations

| | |
|---|---|
| **Status** | 🟡 Partial — fixed-size numeric array lifetimes and invariant borrowed string temporaries in straight-line counted loops; `StringByteRead` removes one-character substring temporaries; changing-length strings remain open |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/LoopTemporaryReuse.cs` (`looptemp-reuse`); `Ir/Passes/StringByteRead.cs` (`strbyte`) |
| **Tests** | `PowerBasic.Compiler.Tests/Ir/O0290LoopTemporaryReuseTests.cs` |
| **Related** | [O0068](O0068-array-zero-fill-elision.md), [O0286](O0286-allocation-elimination.md), [O0009](O0009-string-temp-economy.md), [O0329](O0329-array-contraction.md) |

## The idea

A temporary allocated and freed inside a loop body is allocated and freed **once
per iteration**. If its size is stable, the storage can be allocated once before
the loop and reused — turning N allocations into one.

This is the general form of what [O0208](O0208-inplace-literal-append.md)
achieves for the specific self-append shape.

## Implemented slices

`LoopTemporaryReuse` handles fixed-size numeric dynamic-array heap temporaries in
a canonical counted loop. It moves the loop's single `rt_arr_alloc(bytes)` to the
preheader and the matching `rt_arr_free(ptr, bytes)` to the exit when all of the
following are proven:

- the byte count is a positive compile-time constant and the loop executes more
  than once; explicit REDIM extent arithmetic is evaluated with the shared IR
  constant-folding semantics even though O0290 runs before ordinary InstCombine;
- the iteration follows a single-entry straight-line work path (including PB's
  separate `for.inc` latch when present), and the allocation and free may occupy
  different blocks; work in a preceding block must be limited to phi selection
  and branching;
- the allocation address and all derived GEPs stay inside the allocation/free
  lifetime and are used only for direct loads/stores;
- the work block contains no other calls, so no other allocation can get above
  this block in PB's topmost-only bump allocator and no callee can observe its address;
- every load from the buffer is covered by stores from the **current** iteration,
  including stores in earlier blocks on that same work path.
  This last proof preserves `rt_arr_alloc`'s zero-fill semantics: bytes left by a
  previous iteration can never become newly observable;
- the header contains only phi selection, the counted-loop comparison and branch,
  so moving allocation ahead of it cannot reorder an independent trap/error ahead
  of a possible out-of-memory failure.

The pass runs after `mem2reg` and the O0320–O0329 data-layout transforms, but
before [O0308](O0308-speculative-overflow-elimination.md)'s loop versioning and
before loop unrolling. That ordering exposes descriptor-held allocation results
as SSA values while keeping the original one-allocation loop lifetime intact:
both of the later passes duplicate the loop body, and a cloned lifetime is no
longer the single alloc/free pair this proof needs.

, `SPACE# O0290 — Temporary reuse across loop iterations

| | |
|---|---|
| **Status** | 🟡 Partial — fixed-size numeric array lifetimes and invariant borrowed string temporaries in straight-line counted loops; `StringByteRead` removes one-character substring temporaries; changing-length strings remain open |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/LoopTemporaryReuse.cs` (`looptemp-reuse`); `Ir/Passes/StringByteRead.cs` (`strbyte`) |
| **Tests** | `PowerBasic.Compiler.Tests/Ir/O0290LoopTemporaryReuseTests.cs` |
| **Related** | [O0068](O0068-array-zero-fill-elision.md), [O0286](O0286-allocation-elimination.md), [O0009](O0009-string-temp-economy.md), [O0329](O0329-array-contraction.md) |

## The idea

A temporary allocated and freed inside a loop body is allocated and freed **once
per iteration**. If its size is stable, the storage can be allocated once before
the loop and reused — turning N allocations into one.

This is the general form of what [O0208](O0208-inplace-literal-append.md)
achieves for the specific self-append shape.

## Implemented slices

`LoopTemporaryReuse` handles fixed-size numeric dynamic-array heap temporaries in
a canonical counted loop. It moves the loop's single `rt_arr_alloc(bytes)` to the
preheader and the matching `rt_arr_free(ptr, bytes)` to the exit when all of the
following are proven:

- the byte count is a positive compile-time constant and the loop executes more
  than once; explicit REDIM extent arithmetic is evaluated with the shared IR
  constant-folding semantics even though O0290 runs before ordinary InstCombine;
- the iteration follows a single-entry straight-line work path (including PB's
  separate `for.inc` latch when present), and the allocation and free may occupy
  different blocks; work in a preceding block must be limited to phi selection
  and branching;
- the allocation address and all derived GEPs stay inside the allocation/free
  lifetime and are used only for direct loads/stores;
- the work block contains no other calls, so no other allocation can get above
  this block in PB's topmost-only bump allocator and no callee can observe its address;
- every load from the buffer is covered by stores from the **current** iteration,
  including stores in earlier blocks on that same work path.
  This last proof preserves `rt_arr_alloc`'s zero-fill semantics: bytes left by a
  previous iteration can never become newly observable;
- the header contains only phi selection, the counted-loop comparison and branch,
  so moving allocation ahead of it cannot reorder an independent trap/error ahead
  of a possible out-of-memory failure.

The pass runs after `mem2reg` and the O0320–O0329 data-layout transforms, but
before [O0308](O0308-speculative-overflow-elimination.md)'s loop versioning and
before loop unrolling. That ordering exposes descriptor-held allocation results
as SSA values while keeping the original one-allocation loop lifetime intact:
both of the later passes duplicate the loop body, and a cloned lifetime is no
longer the single alloc/free pair this proof needs.

, numeric `STRING# O0290 — Temporary reuse across loop iterations

| | |
|---|---|
| **Status** | 🟡 Partial — fixed-size numeric array lifetimes and invariant borrowed string temporaries in straight-line counted loops; `StringByteRead` removes one-character substring temporaries; changing-length strings remain open |
| **Stage** | IR middle end |
| **Source** | `Ir/Passes/LoopTemporaryReuse.cs` (`looptemp-reuse`); `Ir/Passes/StringByteRead.cs` (`strbyte`) |
| **Tests** | `PowerBasic.Compiler.Tests/Ir/O0290LoopTemporaryReuseTests.cs` |
| **Related** | [O0068](O0068-array-zero-fill-elision.md), [O0286](O0286-allocation-elimination.md), [O0009](O0009-string-temp-economy.md), [O0329](O0329-array-contraction.md) |

## The idea

A temporary allocated and freed inside a loop body is allocated and freed **once
per iteration**. If its size is stable, the storage can be allocated once before
the loop and reused — turning N allocations into one.

This is the general form of what [O0208](O0208-inplace-literal-append.md)
achieves for the specific self-append shape.

## Implemented slices

`LoopTemporaryReuse` handles fixed-size numeric dynamic-array heap temporaries in
a canonical counted loop. It moves the loop's single `rt_arr_alloc(bytes)` to the
preheader and the matching `rt_arr_free(ptr, bytes)` to the exit when all of the
following are proven:

- the byte count is a positive compile-time constant and the loop executes more
  than once; explicit REDIM extent arithmetic is evaluated with the shared IR
  constant-folding semantics even though O0290 runs before ordinary InstCombine;
- the iteration follows a single-entry straight-line work path (including PB's
  separate `for.inc` latch when present), and the allocation and free may occupy
  different blocks; work in a preceding block must be limited to phi selection
  and branching;
- the allocation address and all derived GEPs stay inside the allocation/free
  lifetime and are used only for direct loads/stores;
- the work block contains no other calls, so no other allocation can get above
  this block in PB's topmost-only bump allocator and no callee can observe its address;
- every load from the buffer is covered by stores from the **current** iteration,
  including stores in earlier blocks on that same work path.
  This last proof preserves `rt_arr_alloc`'s zero-fill semantics: bytes left by a
  previous iteration can never become newly observable;
- the header contains only phi selection, the counted-loop comparison and branch,
  so moving allocation ahead of it cannot reorder an independent trap/error ahead
  of a possible out-of-memory failure.

The pass runs after `mem2reg` and the O0320–O0329 data-layout transforms, but
before [O0308](O0308-speculative-overflow-elimination.md)'s loop versioning and
before loop unrolling. That ordering exposes descriptor-held allocation results
as SSA values while keeping the original one-allocation loop lifetime intact:
both of the later passes duplicate the loop body, and a cloned lifetime is no
longer the single alloc/free pair this proof needs.

, a literal constructor or a stable duplicate
when the original construction is the first executable work in each iteration,
its operands are loop-invariant, all intervening calls borrow that handle
(`rt_str_len_borrow` or `rt_print_strview`), and there is one matching explicit
`rt_str_free`. Literal and duplicate sources additionally require no stores in
the work path. The pass neither changes the string descriptor nor introduces
new runtime calls. Other consumers and changing string contents are rejected.

## Applies to

One implemented case is a scratch dynamic array whose contents are completely
written before they are read on each trip, for example a fixed-size `REDIM` /
`ERASE` buffer used only inside a counted `FOR` loop.

The broader motivating string case remains useful:

```basic
DIM i%, line$
FOR i% = 1 TO 1000
  line$ = "row " + STR$(i%)  ' a fresh temp every iteration
  PRINT line$
NEXT
```

but PB's current dynamic-string representation stores an exact block length and
has no spare-capacity field. Reusing a general string buffer across changing
lengths therefore needs either a runtime/descriptor representation change or a
specialized builder path; it cannot be implemented soundly by merely moving the
existing `rt_str_*` calls. [O0353](O0353-string-capacity-hoisting.md) already
covers one exact-trip append-builder shape without changing that ABI.

## Extension requirements

- **Must:** reuse an invariant, privately owned string temporary in an exact counted
  loop with more than one trip when its only observations are non-consuming
  string length or print-view calls and it has one explicit matching free.
  Hoist construction and sink that free, keeping every observation in place.
- **Must:** reject loop-variant constructor arguments, consuming or escaping
  uses, additional heap operations, external entries, early exits and any
  potentially trapping or observable instruction before the original construction.
- **Should:** accept a straight-line chain of work blocks for numeric array
  temporaries; require one entry and one exit, and carry the same current-trip
  overwrite proof across block boundaries.
- **Could:** extend the lifetime proof to branching regions in a future change.
- **Won't:** change the string descriptor ABI or infer pointer element widths in
  this extension.

Given a private invariant string constructed before any observable work, when
the loop runs multiple times, then the same handle serves its borrowed readers
and is freed only after the final trip. Given a changing constructor argument
or a consuming reader, when the pass runs, then the lifetime stays unchanged.
Given an array written and read in consecutive blocks, when every trip visits
both blocks, then one allocation suffices; if a read precedes its covering
write or an external edge enters the lifetime, then it must not be moved.

The transformation is an original implementation based on PB's existing runtime
ownership contract and the loop-hoisting/alias-safety principles in the
[MLIR buffer loop hoisting documentation](https://mlir.llvm.org/docs/Passes/#-buffer-loop-hoisting).
No external implementation code is reused.

## What remains

- Extend the matcher to conditional or branching temporary lifetimes while proving
  allocation dominance and deallocation post-dominance over every iteration.
- Support bounded/grow-on-demand string temporaries once their representation can
  retain capacity independently of logical length.
- Consider pointer-element arrays once the pass has target data-layout facts; the
  current implementation deliberately refuses pointer-width coverage proofs in
  target-neutral IR.
