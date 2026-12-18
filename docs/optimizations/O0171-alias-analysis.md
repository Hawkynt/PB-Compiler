# O0171 — Alias analysis (basic, type-based, allocation-site)

| | |
|---|---|
| **Status** | 🟡 Width-aware, typed-storage, checked numeric element type-based, array and owned-handle provenance plus the [O0263](O0263-allocation-site-alias.md) allocation-site layer implemented; full dialect-oracle validation outstanding |
| **Stage** | Analysis infrastructure |
| **Source** | `Ir/Analysis/IrAliasAnalysis.cs`, `Ir/Analysis/IrPointerIdentityAnalysis.cs`, `Ir/Analysis/IrAliasProvenance.cs`, `Ir/Analysis/IrAliasProvenance.Handles.cs` |
| **Verified by** | `AliasAnalysisTests`, `AliasProvenanceTests`, `MemorySsaTests`, `GvnTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0060](O0060-memory-ssa.md), [O0140](O0140-load-store-motion.md), [O0152](O0152-vector-alias-versioning.md), [O0161](O0161-function-summaries.md), [O0172](O0172-loop-dependence-analysis.md) |
| **Split into** | [O0262](O0262-type-based-alias.md), [O0263](O0263-allocation-site-alias.md) |

## The idea

Most advanced optimizations refuse to fire without an answer to "can these two
accesses touch the same byte?". Three layers, in increasing precision:

1. **Basic** — distinguish storage objects and byte ranges. Distinct local
   allocations and distinct globals do not alias; constant GEPs are reduced to
   root + byte offset; the access width decides whether two offsets overlap.
2. **Type-based** — two accesses through incompatible element types cannot
   alias, where BASIC's semantics permit that conclusion (PB has no unions of
   convenience except `UNION` itself, which must be excluded).
3. **Allocation-site** — two independently `DIM`ed dynamic arrays or independently
   allocated strings are distinct objects, and stay distinct through copies of
   their descriptors.

PB is a good candidate: its aliasing entry points are **few and explicit** —
`VARPTR`/`STRPTR` escape, `BYREF` parameters, `@p` stores, `PEEK`/`POKE` after
`DEF SEG`, inline asm, external unit calls — so everything else can eventually
be made precise without pretending arbitrary pointers are independent.

## Implemented basic layer

`IrAliasAnalysis` answers `NoAlias`, `MayAlias`, `PartialAlias` or `MustAlias`
for two typed memory accesses. A query is a pointer **and its access type**: the
width is essential because a two-byte access at offset 0 overlaps a two-byte
access at offset 1 even though the starting pointers differ.

The current provenance model deliberately recognizes only facts carried directly
by the IR:

- distinct `alloca` roots are disjoint;
- distinct global-variable roots are disjoint;
- nested constant byte-offset GEPs are flattened;
- constant element-indexed GEPs are scaled when the element has a
  target-independent width;
- unknown/dynamic offsets, pointer-sized elements, BYREF/loaded pointers, casts
  and explicit far pointers conservatively answer `MayAlias`.

`RedundantMemory` ([O0047](O0047-ir-redundant-memory.md)) and `DeadStoreElim`
([O0048](O0048-ir-dead-store-elimination.md)) are the first consumers. This also
fixes two width bugs in their former private alias tests: a partial overlapping
store now invalidates a cached wider load, and a narrow store at the same start
address no longer kills a wider earlier store unless it covers the whole range.

## Implemented allocation-site layer

[O0263](O0263-allocation-site-alias.md) adds conservative provenance for live
runtime array allocations and nonempty string handles, including non-escaping
descriptor copies. The typed alias query and array-fact analysis use these facts
when both memory ranges are provably within their objects.

## Implemented type-based layer

[O0262](O0262-type-based-alias.md) refines otherwise ambiguous different roots
using explicit source-proven checked numeric array element types. Untyped
pointers, unchecked elements and deliberate overlays remain conservative.

## Why it matters for the loop family

The next layer is [O0172](O0172-loop-dependence-analysis.md): affine loop-access
analysis needs an oracle for whether two base objects can alias before solving
subscript equations has any meaning. Once that exists, loop interchange, tiling,
distribution/fusion and vector alias versioning can share the same legality facts
instead of each inventing a syntactic proxy.

## Provenance extension requirements

**Must**

- Keep existing exact-address and byte-range answers authoritative. Only refine
  MayAlias to NoAlias when all possible storage roots and in-object ranges are
  proven disjoint.
- Recognize fresh, positive-sized byte-array allocations from the declared
  runtime allocation ABI. Follow constant offsets, pointer-preserving casts,
  and copies through private descriptor slots. Each load uses all of its reaching definitions; an
  uninitialized path prevents a proof. Do not treat
  a release, escaped descriptor, arbitrary call, integer cast or raw far
  pointer as a fresh allocation. Recognize allocate-copy-release only when the
  old object and matching extent are known; never prove a released root live.
- Use storage element types only when backed by actual typed storage
  provenance. Different access types alone do not prove disjointness: UNION,
  DIM AT, FIELD, LSET, explicit pointer dereferences and raw address operations
  can all overlay storage. Signedness is not a storage distinction.
- Reuse the existing Mod/Ref and Memory SSA analyses: read-only or memory-free
  calls do not define memory; unknown calls and lifetime effects remain barriers.

**Should** recognize finite alternatives in pointer select/phi values and
reject cyclic or incomplete provenance conservatively.

**Could** extend lifetime proofs to allocations repeated in loops and escaped
or shared descriptors.

**Won't** treat DOS string handles as byte addresses: the runtime represents
them as indices into a compacting descriptor table, including the shared empty
handle. Use the separate allocation-handle query for identity; it must never be
converted into byte-range alias facts for string data or an EMS page frame.

### Observable behavior

- Given two distinct positive-sized fresh array allocations with confined uses,
  when queried for in-bounds accesses, then they are NoAlias.
- Given a copied private descriptor, when its single dominating store is
  known, then a load retains the original allocation's provenance.
- Given a choice of typed storage objects, when every alternative is disjoint
  from the other access, then the query is NoAlias.
- Given successive or branch-dependent writes to a private descriptor, each
  read uses every reaching write; a read before initialization stays unknown.
- Given a bounded integer displacement and a positive lower bound on allocation
  size, every possible accessed byte must fit inside the minimum extent. Narrow
  GEP indices must agree under both signed extension (LLVM) and the C emitter's
  numeric interpretation.
- Given overlapping differently typed accesses, an escaped allocation,
  an ambiguous descriptor, zero or unknown allocation size, or an unbounded
  displacement, then no new NoAlias fact is inferred.
- Given an intervening proven-disjoint store, when Memory SSA walks a load's
  clobber chain, then that store does not clobber the load.

### Reference and scope

The public [LLVM Alias Analysis model](https://llvm.org/docs/AliasAnalysis.html)
and [MemorySSA model](https://llvm.org/docs/MemorySSA.html) supply the conceptual
reference (documentation only). PB's runtime ABI and the existing IR are the
authoritative storage contracts; implementation is independent managed C#.

Unknown, escaped/shared, or repeated allocations remain conservative.
External dialect-oracle validation in both optimizer modes remains outstanding. The existing Mod/Ref and Memory SSA infrastructure is
already present on main.

The lifetime proof accepts only allocation blocks that cannot execute twice in
one invocation. A validated runtime array release or reallocation may coexist
with unrelated live roots, but any root passed to a lifetime-ending operation
remains unknown to the context-free query. Pointer-count allocators use the
minimum two-byte element size across the supported targets. Unknown calls,
raw addressing and malformed lifetime operands remain barriers.

### Allocation handles

The same oracle exposes `AliasAllocationHandles` for explicitly identified
allocation domains (string, HUGE, EMS). Unlike the byte query it compares
live allocation identities, not dereferenceable addresses. Distinct nonempty
string literals and known nonempty duplicates, separately allocated HUGE
segments and EMS handles are distinct while their uses are confined. Follow
private descriptor copies and finite SSA alternatives. Empty strings,
unknown producers, releases, pointer/integer escape, raw address operations
and ambiguous reaching definitions cannot supply a new disjointness fact.

Given two independently allocated nonempty strings, when their handles are
queried before any possible retirement, then they are NoAlias in the string
handle domain, while their raw-byte query remains MayAlias. Given independent
HUGE or EMS allocations, when queried in their respective handle domain,
then they are NoAlias; this does not disambiguate arbitrary segment:offset
or EMS frame accesses. Given an empty or released handle, then no new NoAlias
fact is inferred. The context-free proof deliberately rejects a function
containing unmodeled release or raw memory operations, including cases where
more precise program-point lifetime analysis could recover a proof.

The runtime-array and string-handle layer of [O0263](O0263-allocation-site-alias.md) is
separate; wider coverage for dynamic extents, escaped descriptors and path-sensitive
lifetimes is tracked there.
