# O0059 — Scalar replacement of aggregates (SROA)

| | |
|---|---|
| **Status** | 🟡 Partial — independent local fields, proven whole-record copy/raw-equality decomposition, per-copy dead-field scalarization with whole-record readers, nested constant address analysis, nested/declared padding, unobserved numeric fields, and partial promotion around overlapping views implemented |
| **Stage** | Mid-end, IR byte-region analysis |
| **Source** | `Ir/Analysis/AggregateRegionAnalysis.cs`, `Ir/Passes/AggregateBlockScalarization.cs`, `Ir/Passes/ScalarReplaceAggregates.cs`, `Ir/IrLowering.cs` (declared padding), followed by `Mem2Reg` |
| **Gate** | Standard optimized IR pipeline |
| **Verification** | `AggregateDeadFieldScalarizationTests`, `AggregateBlockScalarizationTests`, `AggregateZeroCostTests`, `AggregateRawBitFloatingEqualityTests`, `AggregateNestedAddressTests`, `BackendArrayUdtDifferentialTests`, `tests/diff/SROA.BAS` |
| **Related** | [O0015](O0015-udt-zero-cost.md), [O0058](O0058-386-register-allocation.md), [O0011](O0011-literal-overlap-pooling.md) (shared escape-analysis direction) |

## The idea

UDT lowering starts from a representation that is deliberately simple and always correct: a packed
`alloca i8, N` plus typed loads and stores at constant byte offsets. Whole-value assignment and BYVAL
entry copies use `llvm.memcpy`; whole-value `=`/`<>` uses `rt_mem_compare` so the initial IR preserves
the record's actual bytes rather than inventing higher-level field semantics.

The optimized pipeline now has two aggregate stages:

1. `AggregateBlockScalarization` examines whole-record copies/comparisons. It recovers the typed regions
   observed around local packed records. Comparisons and generally-observable copies require a complete,
   gap-free, non-overlapping partition of the exact extent. A copy into a non-escaping local destination can use a
   narrower proof: only scalar regions that can be read before a definite overwrite need to be
   snapshotted. A reachable whole-object reader requires complete coverage of observable bytes.
2. `ScalarReplaceAggregates` then handles the resulting ordinary field loads/stores. Independent regions
   become typed scalar allocas; the immediately following `Mem2Reg` sweep promotes those slots into SSA
   when normal data flow permits it.

That gives O0059 these implemented cases:

- **Scalar replacement** — independent fields become ordinary scalar values and can register-allocate,
  constant-propagate, value-number, and die like handwritten locals. Both aggregate stages use the same
  proof, including chains of bounded constant byte addresses;
- **Whole-record copy decomposition** — a proven complete layout turns `memcpy` into scalar loads at the
  original copy point plus scalar stores. Later SROA/mem2reg can then remove the materialized records;
- **Dead-field copy pruning** — for a non-escaping local destination, even when exact whole-record
  readers are present, regions dead at the particular copy do not keep the `memcpy` alive. Observable regions are still
  loaded at the original copy point before any destination store, preserving the same snapshot semantics;
- **BYVAL snapshot scalarization** — when all bytes are proven by independent scalar fields, the entry
  copy becomes scalar loads from the incoming record pointer at the original copy point, preserving
  the entry snapshot while removing the block-copy temporary;
- **Raw whole-record equality** — `rt_mem_compare(...) ==/!= 0` becomes conjunction/inversion of
  per-region equality. Integer regions compare directly; IEEE binary32/binary64 regions first bitcast
  to same-width integers; EXTENDED and MBF regions compare their actual storage bytes rather than
  use a numeric conversion or an unsupported integer carrier;
- **Declared padding** — for small layout gaps known to be padding, whole-record operations preserve the actual bytes using independent unsigned byte slots;
- **No aggregate runtime representation** — the optimization introduces no descriptors, tags, boxing,
  dictionaries, or dispatch machinery;
- **Conservative union handling** — distinct overlapping regions keep their shared backing storage,
  preserving `UNION` aliasing/type-punning semantics; disjoint fields can still be promoted.

## Applies to

```basic
TYPE Vec
  x AS INTEGER
  y AS INTEGER
END TYPE

FUNCTION CopyAndDot%(BYVAL ax%, BYVAL ay%, BYVAL bx%, BYVAL by%)
  DIM a AS Vec, b AS Vec
  a.x = ax% : a.y = ay%
  b = a
  IF b.x = bx% THEN b.y = by%
  CopyAndDot% = b.x * bx% + b.y * by%
END FUNCTION
```

The source record `a`, destination record `b`, and whole-value copy can all disappear when the typed
observations prove both two-byte fields and therefore all four bytes of `Vec`. The copy semantics do
not disappear: scalar loads are placed at the original copy point first, and later SSA/data-flow
optimization removes storage only after the values themselves carry the same snapshot.

A local destination can now also scalarize when one field is never observed at all. In that case the
proof is different: the optimizer first establishes that the destination does not escape, then copies
only scalar regions that can reach a read before a definite overwrite. The analysis follows CFG
successors including loop backedges. Exact whole-record reads observe all not-yet-overwritten bytes;
if such a read is reachable before a subsequent whole-record overwrite, the layout must be complete.
An address escape rejects the proof.

The same path applies to a PB 3.6 generic `TYPE` after monomorphization: the generic template is
already cloned into a concrete UDT before IR lowering, so aggregate analysis sees no generic machinery
at all.

## Byte semantics and the safety boundary

The proof is intentionally narrower than ordinary source-level field reasoning:

- dynamic offsets decline;
- out-of-bounds accesses decline;
- constant nested byte GEPs, element-indexed GEPs with a target-independent stride, and
  same-address-space pointer bitcasts are supported when every intermediate address stays in bounds;
  escaping or otherwise unproven derived pointers decline;
- target-width pointer fields decline for now because their storage width is not target-independent in
  `IrType`;
- layouts with unproven gaps still decline for comparisons and observable copies.
  Small declared padding ranges and independently laid-out numeric fields can complete the layout using raw byte regions. Otherwise an incomplete
  copy layout is accepted only when the destination does not escape and no exact whole-record reader
  can observe its untyped bytes before another whole-record overwrite;
- whole-object operations with dynamic size, volatile copy, unknown storage, or non-equality users
  decline;
- two distinct accessed regions that overlap cannot be separated from each other. Whole-record
  decomposition still requires a non-overlapping layout; later scalar replacement can extract
  disjoint fields even when an overlapping region remains. This keeps `UNION` correct;
- floating equality is never lowered to IEEE `fcmp`. Numeric equality would make `+0` equal `-0` and
  would interpret NaNs rather than compare their stored payload bits. Binary32/binary64 regions instead
  use same-width raw-bit casts followed by integer equality. EXTENDED (80 bits) and MBF (32 or 64
  bits) instead compare unsigned byte loads of the proven region. Unsupported encodings decline.

Whole-record copy decomposition uses byte loads and stores for EXTENDED and MBF instead of routing
those storage representations through floating registers or conversions. The bytes are captured at the
original copy point before any destination store. The scalarization of these block operations does not
by itself make overlapping typed and raw byte views independent: the later region proof retains their
backing storage, but independent fields can still become scalar slots. Binary32/binary64 continue to use the existing typed scalar and bitcast path.

There is a separate `ScalarReplaceArrays` pass for homogeneous small arrays. It additionally proves
that every access has the array element's storage type. This matters because packed UDT backing also
looks like `alloca i8, N`; without the access-width proof an INTEGER field inside a packed record could
be mistaken for one BYTE array element under opaque pointers.

## What "zero cost" claims, and what it does not

Zero cost means the *abstraction* adds no runtime representation or dispatch when a concrete
representation is known at compile time - no descriptors, tags, boxing, dictionaries or generic
machinery. It does not mean the language's observable semantics become free. A `BYVAL` aggregate
still denotes a snapshot, a `UNION` still denotes aliased storage, and a dynamic string still has
its ordinary runtime behaviour. Generic `TYPE`s and procedures are monomorphized before IR lowering
(docs/PB36-LANGUAGE.md) and type aliases are spellings rather than types, so neither survives into the IR to
be optimized away in the first place.

So a whole-record operation can vanish from the final IR without vanishing semantically. For a
proven complete layout the `memcpy` becomes typed loads at the copy point plus stores into
independent fields; `Mem2Reg` then promotes the destination. The dead-field path uses the same copy
point and ordering, but omits bytes that the destination proof says no operation can ever observe.
When later value propagation deletes those stores it is because the scalar data flow already carries
the same observable copied values - not because the copy was declared unnecessary.

## Per-copy field liveness requirements

- **Must:** for a non-escaping local destination whose whole-object uses are exclusively overwriting
  copies, omit a copied region only if no reachable path reads that region before a definite overwrite.
  A typed store to the same region or another exact non-self copy kills the incoming value.
- **Must:** preserve a region if any successor path (including a loop backedge) reads it first;
  retain the original snapshot point and load-before-store ordering for surviving regions.
- **Should:** accept multiple overwriting copies even if the observed destination layout has gaps.
- **Should:** account for exact whole-object readers as described below; unknown calls remain barriers.
- **Won't:** infer pointer widths, reinterpret overlapping fields, or assume anything about escaped
  addresses; these remain on the existing conservative path.

Given a copy and a field overwritten on every path before its first read, when block scalarization
runs, then that copy emits no load or store for the field. Given a conditional overwrite, when a
path can read the original value, then the original snapshot remains. Given a subsequent whole
copy into the same local, when the first copy's value cannot reach a read, then the first copy
can disappear independently. The analysis is an original implementation of ordinary CFG liveness;
see [LLVM SROA](https://llvm.org/docs/Passes.html#sroa-scalar-replacement-of-aggregates) for context.

## Whole-object reader liveness requirements

- **Must:** an exact whole-record comparison or copy from a local reads every byte of that
  local. On any path reaching such a reader before a definite overwrite, retain the original
  value of each region not already overwritten on that path.
- **Must:** a gap in the typed layout is observable if any whole-record reader can reach the
  original copy before a subsequent exact overwriting copy. In that case require the existing
  complete layout proof; never assume that padding has a particular value.
- **Should:** discard earlier snapshots even with an incomplete layout when no whole-object
  reader can reach those bytes before a later full overwrite.
- **Won't:** model unknown, volatile or escaping calls as precise whole-record accesses.

Given a complete record copy followed by a store to one field and then whole-record equality,
when block scalarization runs, then only the still-live original fields are loaded from the
source. Given a gap and an exact whole-record reader after a later overwriting copy, when the
first snapshot is otherwise unused, then it can disappear. Given a gap read before an overwrite,
then the original copy must remain unless the entire layout can be proven.

## Nested local address requirements

- **Must:** recover a field reached through a chain of constant byte or fixed-stride element GEPs
  and same-address-space pointer bitcasts from the same local allocation, using the existing
  pointer-identity analysis. Every intermediate offset must be within the original allocation
  (including one-past); every actual access must fit its extent. Unknown strides and arithmetic
  overflow decline.
- **Must:** apply the same non-overlap, typed-access and escape proof to all derived addresses in
  both aggregate stages. Only root-level exact whole-object calls may be admitted by block
  scalarization. Erase derived addresses only after all of their memory uses have been rewritten.
- **Should:** share the byte-region proof rather than have two diverging implementations.
- **Won't:** accept dynamic offsets, unknown pointer arithmetic, address-space changes or
  escaping derived addresses merely because their root is known.

Given independent fields reached through nested constant byte or fixed-stride element addresses
and same-space pointer bitcasts, when aggregate SROA runs, then the fields become typed slots and
no derived address survives. Given an unknown element width, overflow or a change of address space,
then the backing storage remains. Given an escaping nested address,
overlapping regions or an out-of-bounds intermediate address, when SROA runs, then the original
allocation remains. Given a whole-record copy followed by a nested field read, when block
scalarization runs, then the same region proof and copy-point liveness apply.

## Declared padding requirements

- **Must:** preserve each byte of a whole-object copy or equality, including bytes in declared
  layout gaps. Do not equate padding with a zero constant, particularly for a BYVAL input.
- **Must:** recover top-level and independently nested padding from the bound UDT layout and retain that information
  on the local allocation when cloning. Every local operand must agree that a proposed gap
  is padding. The ordinary non-escape and non-overlap proofs remain mandatory.
- **Should:** represent at most 16 otherwise untyped padding bytes as independent unsigned
  byte regions, including trailing padding, so the existing scalar promotion can remove them.
  This bound avoids expanding large reserved buffers into hundreds of instructions.
- **Won't:** assume a layout for unknown local buffers or scalarize
  arbitrarily large padding regions. Do not recover nested gaps through overlapping fields or UNION
  alternatives. Expand fixed arrays of nested records only when their combined padding is at most
  16 bytes; merge adjacent proven gaps before checking coverage.

Given a PB36 aligned record, when all fields and small declared gaps cover the record,
then copies and equality scalarize. Given a BYVAL aligned record with all fields overwritten
before whole-record equality, then only its padding bytes are loaded at entry. Given an
unproven field storage or more than 16 otherwise untyped bytes, then the whole operation remains
when those bytes are observable. Given a packed outer record containing an aligned inner record,
when its independent fields are observed, then the inner padding participates in the same exact
byte partition (including adjacent outer padding). Given an overlapping outer layout, then no
nested gap is assumed to be padding.

## Unobserved numeric field requirements

- **Must:** a whole-object reader observes numeric fields even when no typed instruction names
  them. Preserve their actual storage bytes; never replace the unobserved field by a constant.
- **Must:** use bound, non-overlapping scalar field ranges and declared padding as the proof.
  Every local operand must independently cover each missing byte. Do not infer fields through
  UNION or explicit overlays, or infer storage for pointers, strings or unknown buffers.
- **Should:** use the existing bounded raw-byte regions, with one shared 16-byte budget for
  all missing bytes; contiguous fixed numeric arrays may contribute their whole range.
- **Won't:** infer typed reads or writes for unknown call effects or promote overlapping views.

Given a BYVAL record with a numeric field never named in the function, when its other field
is overwritten and the record compared, then the original unobserved bytes are loaded at
entry and participate in equality. Given a local record with an unobserved numeric field,
when a whole reader observes a copy, then that field is preserved rather than discarded.
Given unproven string storage, an overlapping layout or missing metadata, the corresponding
whole operation remains when the gap is observable.

## Wide and non-IEEE floating storage requirements

- **Must:** preserve all ten bytes of an EXTENDED region and all four/eight bytes of MBF storage
  during a whole-record copy or equality. Do not compare numeric values, convert the encoding,
  or introduce a target-specific 80-bit integer instruction.
- **Must:** emit raw unsigned byte loads, and for copies capture every byte before any destination
  store. Keep the existing independent-region and bounds proofs. Later scalar replacement must
  decline when the raw views overlap typed accesses.
- **Should:** use the same path for equality and inequality, and retain the existing binary32/64
  scalar path.
- **Won't:** claim that a numeric floating slot can be promoted through arbitrary raw-byte views,
  or change the floating-point ABI in this optimization.

Given a proven ten-byte EXTENDED region, when equality is scalarized, then ten integer byte
comparisons cover offsets 0 through 9 with no floating load or cast. Given MBF storage, when
equality is scalarized, then every storage byte is compared without converting its format.
Given an EXTENDED copy into a local destination, then the ten byte loads precede the ten byte stores.

## Partial promotion requirements

- **Must:** prove every use of a local allocation is a bounded constant address or a typed
  load/store before promoting any region. Escapes, unknown calls and dynamic offsets reject
  the entire allocation.
- **Must:** form connected components of intersecting byte intervals, including transitive
  overlaps. A component containing different overlapping views retains its original byte-backed
  storage and offsets; an independent region becomes a typed slot.
- **Must:** leave whole-record decomposition's non-overlap proof unchanged. Remove only addresses
  with no remaining users, and keep the original backing if any overlapping component remains.
- **Should:** promote disjoint numeric fields next to EXTENDED/MBF byte views or UNION overlays.
- **Won't:** reinterpret overlapping values or shrink the remaining byte-backed allocation.

Given a record containing a long view overlapping two short views and a separate INTEGER,
when scalar replacement runs, then the INTEGER moves to a scalar slot while all three overlapping
views retain their original common backing. Given a remaining whole-object call or an escaping
derived address, then none of the fields move. Given a second invocation without new information,
then no additional split occurs. This is an original interval-component proof; the LLVM SROA
partitioning concept is documented in [LLVM SROA](https://llvm.org/doxygen/SROA_8cpp.html).

## Validation

The structural tests exercise both aggregate passes and verify the resulting IR. The x86-16
execution test checks a conditional overwrite in both optimizer modes. `tests/diff/SROA.BAS`
adds an independent observable-output case to the existing PB 3.5 oracle battery, including
consecutive snapshots and a loop. The other dialect batteries remain the cross-dialect regression
gate; a dialect without TYPE does not acquire a new source-level TYPE case.

## Still partial

O0059 remains partial rather than complete because useful cases still require stronger proofs or a raw
storage representation:

- EXTENDED and MBF block operations can expand into raw byte operations, but overlapping typed
  and byte views still prevent promotion of the overlapping component itself; disjoint fields can promote;
- pointer-containing aggregates need target-aware storage widths/address-space rules;
- per-copy field liveness handles exact whole-object readers and writers but does not yet
  exploit partial effects of arbitrary calls or infeasible CFG paths;
- escaping, dynamically indexed, and otherwise unproven derived aggregate addresses remain materialized;
- larger padding regions, unproven field storage and nested gaps through overlapping layouts
  remain byte-backed when their bytes are observable.

Those are optimization opportunities, not permission to weaken the language's existing byte and
aliasing semantics.
