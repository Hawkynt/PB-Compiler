# O0294 — String-builder recognition

| | |
|---|---|
| **Status** | ✅ Implemented (ownership-proven loop builders) |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/StringBuilderRecognition.cs`, `Runtime/DosRuntime.Strings.cs`, `Runtime/Portable/PortableRuntime.Strings.cs`, `runtime/pbc_rt.c` |
| **Verified by** | `StringBuilderRecognitionTests`, `StringBuilderCapacityTests`, `tests/diff/STRBLDR.BAS` |
| **Related** | [O0208](O0208-inplace-literal-append.md), [O0024](O0024-multi-concat.md), [O0290](O0290-loop-temporary-reuse.md), [O0353](O0353-string-capacity-hoisting.md) |

## The idea

Repeated concatenation in a loop is quadratic when each step allocates a new
result and recopies the prefix accumulated so far. O0208 already has runtime
entries that can grow the accumulator in place while it remains the topmost heap
block. The missing interaction was O0024: a three-or-more operand expression was
collapsed to `rt_str_concat_n` before the append pass saw it, so a builder still
allocated a fresh whole result once per iteration.

O0294 recognizes the accumulator as a pointer `phi` whose
natural-loop backedge is a left-associated concat chain rooted in a borrow of the
same `phi`. Variable and literal suffixes are then rewritten to
`rt_str_append_var` / `rt_str_append_lit` before O0024 runs. The accumulator's
redundant `rt_str_dup` and assignment `rt_str_free` disappear together: the first
append consumes the old handle, while variable suffixes are borrowed and literals
are copied from their pooled bytes without materializing string handles.

That matters because those suffix temporaries were themselves enough to displace
the accumulator from the top of the DOS string heap.

## Applies to

```basic
DIM i%, out$, parts$(0 TO 999)
FOR i% = 0 TO 999
  out$ = out$ + parts$(i%) + ","
NEXT
```

The `parts$(i%)` read normally lowers through `rt_str_dup`, which allocates a
block above `out$`. O0294 proves that the append runtime only needs to borrow that
source and removes the duplicate; the comma likewise stays as literal bytes.
The two pairwise concatenations therefore become two append calls rather than one
`rt_str_concat_n` allocation that recopies `out$` every iteration.

## Safety boundary

The transform requires all of the following:

- a natural-loop backedge: the `phi` header dominates the latch;
- at least three operands, so ordinary two-operand self-append remains O0208;
- a left-associated chain whose suffix leaves are only `rt_str_dup` variable
  borrows or `rt_str_const` literals;
- private concat intermediates (no shared temporary ownership);
- inside the loop, the old accumulator is used only by the recognized borrow and
  by the matching assignment `rt_str_free`, which must occur after the completed
  concat expression in the same block;
- no error handler or inline assembly, matching the rest of the optimizer's CFG
  safety gates.

Any additional in-loop accumulator read, string-producing call suffix, shared
concat node, irreducible/non-dominated cycle, or different ownership shape leaves
the original expression untouched.

## Completion requirements (MoSCoW)

- **Must:** distinguish logical length from allocated capacity for recognized append operations;
  appending to a non-topmost accumulator with enough reserved space must not copy its prefix.
- **Must:** preserve ordinary string descriptors, byte order, null/empty values, source ownership,
  length checks, and existing allocation-failure behavior. Reserve space opportunistically;
  failure to reserve must not raise an error. On DOS, compacting under heap pressure must
  reclaim unused capacity before reporting out of string space.
- **Must:** retain the existing IR ownership and CFG safety boundary; do not reorder suffix evaluation.
- **Should:** reuse the portable runtime's existing power-of-two allocation classes rather than
  introducing a second string representation.
- **Could:** extend recognition to more loop shapes after separate ownership proofs.
- **Won't:** change the external string ABI or add a new public BASIC feature.

## Observable behaviour

- Given a loop-carried builder and an intervening allocation, when the next append fits the
  accumulator's capacity, then the original handle is retained and only the suffix is copied.
- Given a full capacity, when appending, then the runtime grows geometrically when possible
  and otherwise uses its existing exact-size allocation path.
- Given live strings with spare capacity and heap pressure, when DOS compacts, then it reclaims
  spare bytes, preserves all logical contents, and repairs descriptors.
- Given an empty or aliased suffix, when appending, then the result has exactly the original
  concatenation bytes and the borrowed source is not released.
- Given an unrecognized recurrence, when optimizing, then its original ownership remains intact.

## Capacity-aware append runtime

The DOS descriptor still stores the logical byte length. The four-byte block
header stores its physical capacity instead of duplicating that length. An
append checks the logical sum against `$STRING`, then copies into the existing
block if the sum fits its capacity, even if other blocks follow it. A topmost
block can grow without moving. When a result is exact-sized and topmost, the
runtime attempts to double its capacity (bounded by the string limit and heap
end); this attempt cannot fail the BASIC program. If a non-topmost block runs
out of capacity, the previous exact-size concat path creates a result and the
runtime attempts to reserve its next growth step.

When the heap runs out of space, compaction walks the original physical
capacities, copies only live logical bytes, and resets each live capacity to its
logical length. Thus speculative spare capacity cannot by itself cause an
out-of-string-space error. Under sustained heap pressure the old exact-size
fallback remains possible; the amortized copying improvement applies when
geometric reservations can fit.

The portable runtime already allocates power-of-two blocks. It derives the
usable payload capacity from that allocator's size-class header and appends
without allocation while the result fits. Hosted C/LLVM appends grow a private
byte buffer geometrically, keeping the public handle layout unchanged. They
retry with exact capacity if a larger allocation cannot be satisfied.

Ordinary `FRE()` is not currently lowered by the routed IR (only EMS
`FRE(-11)`). Any future ordinary heap-query lowering must account for unused
capacity consistently; it must not expose speculative reservations as BASIC
string contents.

Recognition remains conservative: string-producing suffix calls, extra
accumulator observations, shared intermediate owners and unproven CFG shapes
are not transformed. O0353's exact-trip prebuild is complementary.

## References / licensing

The implementation is clean-room C# against PB-Compiler's existing IR/runtime
contracts; no external implementation code was copied or translated.

- LLVM, [*Loop Terminology and Canonical Forms*](https://llvm.org/docs/LoopTerminology.html): used for the natural-loop
  header/latch/backedge dominance terminology and proof shape. LLVM is
  Apache-2.0 WITH LLVM-exception.
- Microsoft .NET [`StringBuilder.Capacity` documentation](https://learn.microsoft.com/dotnet/api/system.text.stringbuilder.capacity): used only as a
  conceptual reference for the logical-length-versus-capacity design;
  no .NET source implementation is reused.
