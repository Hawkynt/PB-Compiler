# O0280 — Argument structure reduction

| | |
|---|---|
| **Status** | 🟡 Partial — known-layout descriptor and aggregate reduction implemented; full oracle verification and opaque provenance remain outstanding |
| **Stage** | Whole-program IR |
| **Source** | `Ir/Passes/ArgumentStructureReduction.cs` |
| **Gate** | `--optimize` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/ArgumentStructureReductionTests.cs`, `PowerBasic.Compiler.Tests/Ir/ArgumentStructureReductionExtensionTests.cs`, `PowerBasic.Compiler.Tests/Backend/ArgumentStructureReductionObservableTests.cs` |
| **Related** | [O0069](O0069-dead-parameter-elimination.md), [O0059](O0059-scalar-replacement.md), [O0161](O0161-function-summaries.md), [O0171](O0171-alias-analysis.md), [O0281](O0281-return-structure-reduction.md), [O0282](O0282-internal-calling-convention.md) |

## The idea

A procedure that takes a whole `TYPE` (or a descriptor) but reads only two of
its fields does not need the aggregate. Passing the fields instead removes the
copy or the indirection at every call site — and turns a BYREF aggregate
parameter into `BYVAL` scalars, which then travel in registers
([O0021](O0021-register-parameters.md)).

## Applies to

```basic
TYPE Rect
  x AS INTEGER
  y AS INTEGER
  w AS INTEGER
  h AS INTEGER
END TYPE

FUNCTION Area%(r AS Rect)    ' reads only w and h
  Area% = r.w * r.h
END FUNCTION
```

becomes `FUNCTION Area%(BYVAL w%, BYVAL h%)` internally when every call is under
compiler control.

## Implemented IR slice

`ArgumentStructureReduction` rewrites an internal function signature and all of
its direct calls together. A pointer formal is eligible when every use that
survives in the callee is a scalar integer/float load (or a pointer load when
an explicit target layout supplies its width) from constant, non-overlapping byte regions and the function address has not escaped.

Aggregate provenance is reconstructed interprocedurally instead of inferred from
`ptr` alone:

- direct fixed-size `alloca` and mutable `IrGlobalVariable` arrays with target-independent scalar widths are accepted;
- constant byte/typed GEPs and range-proven dynamic GEPs preserve the root and reduce the remaining extent;
- pointer selections and acyclic phi merges of one root, local pointer reloads with a unique whole-cell MemorySSA clobber and lossless 64-bit round-trips preserve provenance;
- nested typed descriptor fields and pointer-array storage are eligible with explicit 16-, 32- or 64-bit target layouts; ambiguous signed indices and ABI-dependent padded strides decline;
- a forwarded pointer formal is accepted only when the compiler sees every call
  to its owner and every incoming actual recursively resolves to concrete
  aggregate storage;
- recursion or a forwarding cycle without a concrete root declines rather than
  inventing provenance.

This matters because lowering intentionally erases source-level UDT identity at
the pointer boundary. A pointer is therefore never promoted merely because it is
a pointer.

### BYVAL copy-in

Lowering represents a BYVAL UDT parameter as an incoming pointer followed by an
entry `llvm.memcpy.p0.p0.i32` into a private `alloca i8, N`. O0280 recognizes
that exact non-volatile copy-in contract. When the private copy is only read at
eligible constant field offsets, the caller loads those fields before the call,
the scalar values become the callee's snapshot, and the entry memcpy/private
aggregate disappear. The copy must be in the entry block, dominate all selected
reads and precede any potentially aliasing write. Earlier writes to fresh,
in-bounds callee-local storage are harmless.

The full copy size still participates in the provenance/bounds proof: replacing a
four-byte copy by one two-byte field load does not let an unproven two-byte
pointer masquerade as the original four-byte BYVAL record.

The pass runs after the ordinary local scalar-replacement sweep. That sweep only
breaks a BYVAL memcpy apart when the surrounding typed accesses prove a complete
layout of the copied record; the partial-field case O0280 targets therefore keeps
its explicit entry copy and remains recognizable here.

### BYREF mod/ref proof

BYREF fields are different: moving their loads to the call site is legal only if
nothing the callee executes can change the selected bytes first. The pass checks
that per visible call site using concrete roots and byte ranges.

- Direct stores are compared with the selected field locations. Stores to a
  distinct local/global object are harmless; stores through another formal are
  accepted only when its actuals resolve to disjoint concrete storage.
- Calls already proven non-writing by `FunctionSummaries` are ignored.
- Writable direct internal callees are inspected recursively with their pointer
  formals bound to the caller's concrete locations. This permits, for example, a
  helper that writes only to a separate scratch local or a different global.
- Nonvolatile memcpy/memset and `rt_mem_copy` can be discharged when their explicit destination and constant length prove an in-bounds disjoint write.
- Indirect calls, other opaque/external writers, error-handler bodies, inline assembly,
  unresolved pointer provenance, and writable recursive cycles remain barriers.

The check is deliberately stronger than necessary: it rejects a possible write
anywhere in the dynamic call, even when a full CFG ordering proof could show the
write happens only after the last selected load. That keeps the first
location-sensitive mod/ref implementation auditable.

The module pass runs to a finite structural fixpoint: scalarizing a leaf can
expose the forwarding wrapper above it as another load-only aggregate parameter,
so visible forwarding chains collapse without depending on function order.

Repeated loads of one field share one scalar formal. Unchanged formals are
re-created with their new positional indices, call convention/result identity is
preserved, and scalar expansion is admitted by the call cost model. Targetless callers retain a
three-piece cap; native targets price the fields in machine-width slots. SIZE admits two slots,
SPEED on 386+ admits four, and other native objectives admit three. These are conservative
heuristics, not measured cycle estimates;
LLVM likewise exposes a configurable aggregate-expansion limit, although LLVM
24's `ArgumentPromotionPass` constructor currently defaults `MaxElements` to two
(the source-file overview still describes the historical three-operand default).

## Extension requirements (issue #392)

Must:
- Preserve the closed ABI, all-call-site extent and BYREF mod/ref proofs. A
  dynamic GEP is eligible only when its whole proven displacement interval
  fits the concrete object, including the selected fields or full BYVAL copy.
- Recover a pointer loaded from an unescaped local pointer cell when MemorySSA
  identifies a unique whole-cell reaching store, including across blocks and
  intervening disjoint stores. Unknown clobbers and uninitialized paths decline.
  Pointer selections and acyclic phi nodes may merge proven offsets of the same object.
  Exact unsigned 64-bit pointer/integer round-trips preserve ordinary near
  pointer provenance; narrowing or address-space changes do not.
- Recognize nested constant typed field GEPs and fixed-size typed aggregate storage.
  When a concrete target layout supplies a pointer width, also accept flat
  pointer-array descriptors and pointer-valued fields using that width. Without
  a concrete layout, leave target-dependent descriptors intact.
- For nonvolatile LLVM memcpy/memset and the documented `rt_mem_copy` declaration,
  use the destination and constant byte count to reject overlapping writes but
  permit disjoint, in-bounds writes. An out-of-object writer is not evidence of
  disjointness.
  Unknown external effects and device memory remain barriers.
- Delegate the scalar expansion budget to the existing call cost model;
  preserve three pieces as the targetless default. Native targets price
  scalar storage in machine-width units and respect the size/speed objective.

Given a bounded dynamic actual, when every possible field read fits, then
the signature and all visible calls are rewritten; given one out-of-bounds
alternative, then the signature remains unchanged. Given a local pointer
reload with a unique reaching definition, then the same proof applies.
Given a disjoint nonvolatile memory intrinsic, then BYREF promotion is
allowed; overlapping or volatile writes decline. Given a typed field with
known storage size, then the correct byte offset is used. Given a target
budget that rejects the pieces, then no signature change occurs.

Should: extend provenance only where the IR proves identity, extent and
address space; keep narrowing or arithmetic integer/pointer casts, explicit segment:offset
addresses, unknown loads and descriptor layouts without a concrete width conservative.
Could: improve precision through richer reaching-definition and range facts.
Won't: implement writable aggregate return-channel reconstruction here (O0281).

## Remaining limits

- Loaded pointers without a unique local reaching store, cross-root or cyclic
  phi nodes, unbounded GEPs, narrowing integer casts and explicit segment:offset
  addresses are not evidence of valid ordinary aggregate storage.
- Other external runtime effects need individual, checked location contracts.
- Descriptor fields with unknown pointer widths and nonconstant field offsets
  are not promoted. C/LLVM output without an explicit target layout is portable
  and cannot assume a pointer width. Explicit far pointers are not interchangeable with
  near aggregate arguments; the IR restricts them to direct loads/stores.
- Writable aggregate fields / return-channel reconstruction belongs to
  [O0281](O0281-return-structure-reduction.md).
- The observable test runs both optimizer modes for every dialect admitting TYPE
  and procedures, against constructed expected output. The full vintage oracle
  matrix still needs validation; the test does not substitute for that oracle.

## References and licensing

- [LLVM MemorySSA](https://llvm.org/docs/MemorySSA.html): reaching memory definitions and conservative clobber queries.
- [LLVM GEP](https://llvm.org/docs/GetElementPtr.html) and [DataLayout](https://llvm.org/docs/doxygen/classllvm_1_1DataLayout.html): typed address offsets depend on the target storage size. These are behavioral references, not reused source code.

The implementation is original C# over PB-Compiler's IR. The in-repository
`IrRangeAnalysis`, `IrEffects`, `IIrCallCostModel`, `TargetCost`, and runtime
memory contracts supply the implementation-specific facts. External material was
used only to establish behavior and safety requirements; no implementation code,
comments, naming, or control flow was copied or translated.

- LLVM `ArgumentPromotion.cpp` / `ArgumentPromotionPass`: internal by-reference
  arguments may be replaced by direct scalar arguments when loaded parts are
  safe, callers are controlled, and aggregate expansion stays within a
  profitability limit. LLVM is Apache-2.0 WITH LLVM-exception.
- LLVM Alias Analysis documentation: argument promotion relies on conservative
  alias/mod-ref answers to prove a promoted location is not modified before the
  original load.
- GCC IPA-SRA / `-fipa-modref` documentation: interprocedural scalar replacement
  and memory-effect analysis provide the same broad behavioral reference. GCC
  material was used as an independent oracle only; no GCC implementation code
  was reused.
