# O0290 — Temporary reuse across loop iterations

| | |
|---|---|
| **Status** | 🟡 Partial — fixed-size and conditional arrays, invariant and conditional fill strings, integer STR$ and private literal-prefix assignments reuse storage; full oracle verification pending and arbitrary producers remain open |
| **Stage** | IR middle end and runtime |
| **Source** | `Ir/Passes/LoopTemporaryReuse.cs` (`looptemp-reuse`); `Ir/Passes/StringByteRead.cs` (`strbyte`) |
| **Tests** | `PowerBasic.Compiler.Tests/Ir/O0290LoopTemporaryReuseTests.cs`; `PowerBasic.Compiler.Tests/Backend/BackendDialectDifferentialTests.cs` |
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
  separate `for.inc` latch when present) or an acyclic branching region with
  allocation at the work entry and release at the latch;
- the allocation address and all derived GEPs stay inside the allocation/free
  lifetime and are used only for direct loads/stores;
- the work region contains no other calls, so no other allocation can get above
  this block in PB's topmost-only bump allocator and no callee can observe its address;
- every load from the buffer is covered by stores from the **current** iteration.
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

For strings, the pass retains one immutable handle from CHR$, SPACE$, numeric
STRING$, a literal constructor or a stable duplicate when construction is first
in the iteration, its arguments are invariant, and the only users are borrowed
length or print-view calls and one matching free. No descriptor changes are needed.

For fixed-size strings with changing content, numeric
STRING$(constantPositiveLength, code) may reuse an owned handle even when code
varies on every iteration. Allocate the exact length once before the counted
loop; refill all bytes at the original construction point using a non-consuming
runtime entry. Replace the single consuming PRINT or PRINT # with a borrowed full-length
view and release at the exit, provided no other consumer or escape exists. Other calls are rejected except the
non-allocating PRINT newline to the same destination after the observation. Unproven fixed lengths are not candidates for preallocation;
the existing allocator still enforces the length cap.

Given a changing byte code and a stable positive length, when the loop prints
the temporary, then each trip prints its own byte pattern without allocating
again. Given a changing length, the pass may carry a private capacity handle through
the header phi instead. For numeric STRING$ and SPACE$ printed directly to a console or file, the
logical length is the signed-word request clamped to zero, while the descriptor
retains the capacity. The runtime allocates lazily and grows only when the
request exceeds capacity, releasing the previous block before growth. Each
PRINT borrows exactly the logical prefix, never stale trailing bytes; zero requests print no bytes; potentially negative
requests are declined. The single final free releases the carried handle. A proven nonnegative signed-word induction request is required on all targets.
Lazy allocation avoids early allocation failures and preserves the existing
cap check on growth. Direct PRINT CHR$ is left to O0287's allocation-free
stack promotion. The DOS, portable IR and hosted C runtimes implement the
private refill and capacity helpers without changing the general string ABI.

Reference: [MLIR buffer loop hoisting](https://mlir.llvm.org/docs/Passes/#-buffer-loop-hoisting);
the implementation is original and uses PB's existing runtime ownership model.

For an acyclic branching array lifetime, allocation must execute in the unique
work entry and free in the unique latch. Every other work block must have only
in-region predecessors and successors; the latch is the sole back edge.
Current-trip byte coverage is a forward definite-write analysis: a join keeps
only the intersection of its predecessors' covered ranges. Any read lacking
coverage on even one incoming path rejects the transformation. A conditional array allocation and matching release anywhere in the acyclic
work region may instead be retained lazily. A forward lifetime-state proof
requires agreement on whether the temporary is live at every join. The
allocation must precede all uses; each path visiting it must visit the
matching release before returning to the header. At a live join, intersect
current-trip definite-write coverage. At a dead join, discard coverage.
A path skipping allocation may merge only with a path that has already
released the temporary. This proves allocation dominance and release
post-dominance within the iteration without enumerating paths. Use a separate initialized flag because the
DOS array heap can return offset zero for a live allocation. Initialize the
flag once on loop entry, allocate only on the first visited producer path,
and conditionally free on the sole exit. The current-trip definite-write
proof still applies. No other allocation or call may intervene, and the
private address must remain unobservable.
Pointer-element allocations use the same coverage algorithm in element units:
only complete pointer loads/stores and constant pointer-indexed GEPs (or
zero byte displacement) qualify. No target pointer width is guessed.

Given a scratch array written on both sides of a branch, when the paths join
and read the array, then its allocation may be moved around the loop. Given a
path without a covering write, then the original fresh-zero allocation stays.

For fill strings in an acyclic branching iteration, a producer and its sole
PRINT consumer may occupy the same conditional block. The incoming private
capacity is carried through the CFG using SSA phis at joins; an unvisited
producer path leaves capacity unchanged. Even fixed positive lengths allocate
lazily in this case, preserving zero executions and allocation failure order.
At the sole normal exit the capacity is freed once (null is a no-op).
Other calls, escaping handles and unknown lengths remain excluded.

Given a branch that skips the fill, when it reaches the next trip, then the
previous capacity is retained unchanged. Given an always-skipped producer,
then no allocation occurs. Given a pointer array, then whole-element
overwrite coverage is required; partial byte stores cannot establish it.

For directly printed integer STR$ temporaries, signed 8-, 16-, and 32-bit
values and unsigned 8- and 16-bit values use the existing signed 32-bit
formatter, with the original extension semantics. A private loop-carried
handle holds the exact logical length; physical capacity is independent.
Format at the original call site, grow only when necessary, and borrow the
exact formatted length for PRINT or PRINT #. This retains the sign slot,
omits the numeric PRINT trailing space, and preserves the string length cap.
No other users of the private descriptor are permitted.

Given a signed value crossing a decimal digit boundary, when STR$ is printed
on each iteration, then the existing formatter supplies the exact bytes and
the capacity can be retained across shorter results.

For a constant literal prefix of at most 48 bytes followed by a supported
integer STR$, the two constructors and concatenation can become a single
private capacity-bearing formatted result. The bounded prefix leaves room
for the sign, digits and trailing formatter space in the existing DOS
64-byte capture buffer. The same proof accepts a promoted string variable
whose loop-carried old value is freed before replacement and whose only
current-trip reader is a duplicate consumed by PRINT. The initial value
must be null, and no observation may escape the loop; a final destructor
may be replaced with the single retained-handle cleanup. No general
descriptor ABI changes are required.

Given the literal-prefix assignment and sole PRINT consumer, when the
integer crosses a digit boundary, then the combined text has its exact
logical length and the prior buffer is reused if it fits. A subsequent
read of the variable outside the loop rejects this private transformation.

## Applies to

The implemented case is a scratch dynamic array whose contents are completely
written before they are read on each trip, for example a fixed-size `REDIM` /
`ERASE` buffer used only inside a counted `FOR` loop.

The motivating private literal-prefix string case is also supported:

```basic
DIM i%, line$
FOR i% = 1 TO 1000
  line$ = "row " + STR$(i%)  ' a fresh temp every iteration
  PRINT line$
NEXT
```

The runtime uses private capacity-bearing storage for this case; general
strings still retain their existing ownership and length representation.
[O0353](O0353-string-capacity-hoisting.md) covers a separate append-builder shape.

## Extension requirements

- **Must:** preserve each observation in place and reject escaping uses, additional
  heap operations, external entries, early exits and unsafe motion.
- **Should:** accept straight-line and acyclic branching array lifetimes, including
  conditional multi-block lifetimes, with current-trip overwrite coverage.
- **Could:** support additional string producer/consumer contracts.
- **Won't:** infer pointer widths; mixed byte and pointer indexing is declined.

Given an invariant private string, when the counted loop runs multiple times,
then its borrowed readers share one handle. Given changing constructor operands or consuming users outside the explicit
fill/STR$/PRINT contract, then the original lifetime remains. Given an array written
and read across consecutive blocks, then one allocation suffices only when
every read is covered by writes from that trip.

The differential fixture `O0290.BAS` writes to RESULT.TXT so the existing
vintage-compiler oracle batteries compare the observable output, including the
optimized BASIC round trip. It covers fixed-length refills, descending and
ascending capacity requests, a zero request, integer sign/digit boundaries,
and private literal-prefix assignment. The harness explicitly invokes both
optimizer modes for this fixture, and also checks the optimized BASIC round
trip. The direct IR and dialect tests verify the transformation and expected
output. Full vintage-compiler oracle results must be recorded before marking
this page implemented.

## What remains

- Extend the private capacity contract beyond the proven fill, STR$ and literal-prefix forms to arbitrary
  string producers (including floating-point STR$ and arbitrary concatenation), and to other consumers
  whose ownership and logical-length semantics can be proven.
