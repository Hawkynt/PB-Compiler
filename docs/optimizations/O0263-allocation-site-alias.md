# O0263 — Allocation-site alias analysis

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Analysis infrastructure |
| **Source** | `Ir/Analysis/IrAllocationSiteAnalysis.cs`, `Ir/Analysis/IrAliasAnalysis.cs`, `Ir/Analysis/IrArrayFactAnalysis.cs` |
| **Tests** | `AllocationSiteAliasTests`, `BackendDialectDifferentialTests`, `BackendDynamicArrayAliasTests` |
| **Related** | [O0171](O0171-alias-analysis.md), [O0260](O0260-escape-analysis.md), [O0152](O0152-vector-alias-versioning.md) |
| **Split from** | [O0171](O0171-alias-analysis.md) |

## The idea

Two objects created at **different allocation sites** are distinct, and stay
distinct through copies of their descriptors. For PB that means two separately
`DIM`ed dynamic arrays, and two separately allocated strings, never overlap —
even though both live in the same heap and neither has a compile-time address.

That is the fact `c(i) = a(i) + b(i)` needs to vectorize when the arrays are
dynamic rather than static.

## Applies to

```basic
DIM a%(), b%(), c%()
REDIM a%(0 TO 999), b%(0 TO 999), c%(0 TO 999)
FOR i% = 0 TO 999
  c%(i%) = a%(i%) + b%(i%)   ' three distinct allocation sites
NEXT
```

## What it needs

- Tracking a **handle's provenance** through assignment and BYREF passing —
  which is where escape analysis ([O0260](O0260-escape-analysis.md)) supplies
  the boundary conditions.
- `SWAP`, `REDIM PRESERVE` and array-descriptor aliasing must be modelled, or
  the provenance chain breaks silently.
- Where provenance is lost, the runtime range check
  ([O0152](O0152-vector-alias-versioning.md)) is the fallback.

## Contract (O0263)

**Must:** distinguish known nonempty, live allocations by the IR call site,
not by descriptor address, name, or heap address space. Copies through SSA
bitcasts, agreeing phi/select values and non-escaping scalar descriptor cells
retain the originating site; a SWAP exchanges the reaching definitions.
REDIM PRESERVE produces a new array allocation and invalidates the old site's
lifetime proof. A site is not an individual dynamic instance: equal sites do
not prove must-alias.

**Must:** unknown provenance, empty allocations, escaped descriptors, opaque
calls, unmodelled mutations, conflicting joins, and possible release/reuse
must not produce a disjointness proof. BYREF is not a noalias contract.
Array byte-access disambiguation additionally requires both accesses to be
provably within their allocations; unchecked indexing can otherwise overlap.
String handles are abstract objects, not raw character pointers on DOS.

**Should:** reuse the shared alias query, pointer escape facts and MemorySSA
reaching definitions. Keep the existing basic alias results when the new
proof is unavailable.

**Could:** widen the supported set of runtime producers and infer dynamic
access bounds in future.

**Won't:** remove runtime alias checks solely because descriptor names or
allocation sites differ, nor change allocator or string ownership semantics.

### Given / When / Then

- Given two distinct positive-size array allocations, when their in-bounds
  accesses are queried, then the answer is NoAlias.
- Given copied or swapped descriptor values, when their sites are queried,
  then the origins follow the values rather than the slots.
- Given a resize preserving contents, when querying the new handle, then its
  site is the resize and the released old site's proof is unavailable.
- Given two separately created nonempty strings, when comparing object
  identities, then the objects are distinct; empty or opaque handles are
  unknown.
- Given a BYREF/escaped descriptor, conflicting control-flow definitions,
  a possible free, an unknown call or out-of-bounds access, when queried,
  then allocation-site analysis supplies no disjointness proof.

References: [LLVM alias-analysis interface](https://llvm.org/docs/AliasAnalysis.html)
and [Cornell pointer analysis notes](https://www.cs.cornell.edu/courses/cs4120/2026sp/notes.html?id=pointer)
describe the general allocation-site abstraction and conservative alias
queries. PB runtime contracts are authoritative for freshness and lifetime;
the implementation is original and uses no external code.

## Implementation

`IrAnalyses.AllocationSites` provides function-local, on-demand provenance.
It combines pointer identity and escape facts with MemorySSA reaching
definitions. A supported runtime allocation with a proven positive extent
establishes a site; SSA copies and non-escaping descriptor loads preserve it.
String handles have object identity but are never treated as raw byte
addresses. Release and resize invalidate the affected site's proof; unknown
release targets or opaque effects invalidate the relevant proofs conservatively.

The shared typed alias query accepts allocation-site facts and returns
`NoAlias` for disjoint live allocations with proven in-bounds accesses.
`IrArrayFactAnalysis` consumes this result when walking memory definitions
past unrelated stores. Pointer-element arrays use element units so the proof
does not assume the host's pointer width.

This is the analysis infrastructure, not a vectorizer change. Unknown sizes
or offsets, shared/escaped descriptors, unsupported runtime operations and
ambiguous control flow retain the conservative fallback. Lifetime checks are
whole-function rather than path-sensitive; no runtime alias checks are removed
without an access-range proof.
