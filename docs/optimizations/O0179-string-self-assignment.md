# O0179 — String self-assignment elimination

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR middle end, before SSA promotion |
| **Source** | `Ir/Passes/StringSelfAssignment.cs`, `Ir/Passes/Mem2Reg.cs` |
| **Gate** | `--optimize` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/StringSelfAssignmentTests.cs`, `tests/diff/STRSELF.BAS` (sidecar `STRSELF.diff`) |
| **Related** | [O0015](O0015-udt-zero-cost.md), [O0009](O0009-string-temp-economy.md), [O0178](O0178-empty-string-simplification.md) |

## Contract

- **Must:** given a dynamic string assigned to itself, when optimizing, then emit no
  duplicate, release or store for that assignment. The original cell retains its
  original owned handle, including the null handle of an empty string.
- **Must:** given two copies of the same stable string cell in a comparison,
  when optimizing, then replace the consuming comparison with zero (equal);
  the existing BASIC boolean conversion yields -1 for equality and 0 for
  inequality. Ordering comparisons likewise use the existing predicate.
- **Must:** given different cells, extra uses, intervening operations or an
  unproven address identity, then preserve the original operations.
- **Should:** preserve all printed bytes in faithful and optimized compilation,
  including subsequent copies, replacements and reads.
- **Could:** recognize separately formed equivalent array element addresses
  after proving that evaluation and bounds checks are unobservable.
- **Won't:** infer identity from spelling, skip side-effectful indexing, change
  fixed-length/ASCIIZ assignment, or change the faithful pipeline.

## Ownership and proof

The retired emitter's structural `SameLValue` is no longer available on the
IR path (see [O0215](O0215-udt-self-copy-elision.md)). Instead, match the exact
consecutive handle operations on a single IR storage address, using object
identity and single-use checks. A variable read creates an owned temporary;
assignment releases the former handle and stores the duplicate. Eliminate
the entire sequence together, never just the duplicate or the free.
Where lowering emits only duplicate/store for a shared cell, neither operation
is needed for self-assignment. The original handle remains owned by the cell.
The consuming comparison similarly loses both temporary allocations and its
two releases, leaving the cell untouched. No runtime ABI or reference count
changes are needed.

Error-handler and inline-assembly bodies remain excluded, as in the other
ownership passes. The optimization runs before Mem2Reg, only on the optimizing
entry points; faithful selection retains the original operations.

## Sample

```basic
s$ = "hello"
s$ = s$
IF s$ = s$ THEN PRINT "equal"
PRINT s$
```

The equality prints "equal", followed by "hello"; the self-assignment itself
does nothing. The same applies to empty strings and strings containing NUL. The shared
portable differential fixture runs in both explicit optimizer modes against
every configured vintage dialect oracle; the execution tests also enumerate
every advertised dialect, including those without a staged oracle.

## Reference

The [Microsoft QuickBASIC 4.5 Language Reference](https://www.pcjs.org/documents/books/mspl13/basic/qblang/)
defines assignment and character-wise string comparison. The compiler's own
`Runtime/DosRuntime.Strings.cs` documents the consuming-handle ABI. This
implementation is based on those semantics and the existing IR, not imported code.
