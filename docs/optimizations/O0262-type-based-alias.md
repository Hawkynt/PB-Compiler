# O0262 — Type-based alias analysis

| | |
|---|---|
| **Status** | ✅ Implemented — checked ordinary numeric array-element provenance |
| **Stage** | Analysis infrastructure |
| **Source** | `Ir/Analysis/IrAliasAnalysis.cs`, `Ir/IrInstructions.cs`, `Ir/IrLowering.cs` |
| **Verified by** | `TypeBasedAliasAnalysisTests`, `AliasAnalysisTests`, `MemorySsaTests` |
| **Related** | [O0171](O0171-alias-analysis.md), [O0060](O0060-memory-ssa.md) |
| **Split from** | [O0171](O0171-alias-analysis.md) |

## The idea

Two accesses through incompatible **element types** cannot touch the same
storage — an `INTEGER` array element and a `SINGLE` array element are never the
same byte, unless the program deliberately overlays them.

BASIC makes this easier to justify than C does: there is no arbitrary pointer
casting, and the deliberate overlays are all *named* — `UNION`, `DIM … AT`,
`FIELD`, `LSET`, and pointer dereferences with an explicit type.

## Applies to

```basic
DIM a%(0 TO 99), f!(0 TO 99), i%
FOR i% = 0 TO 99
  a%(i%) = a%(i%) + 1        ' cannot alias f!(), whatever the indices
  f!(i%) = f!(i%) * 2.0
NEXT
```

## What it needs

- A type-compatibility relation over PB's scalar and aggregate types, with the
  overlay constructs as **explicit exclusions** rather than assumptions.
- Care with `UNION` and `DIM … AT`, where two different types *do* name the same
  storage by design — those must poison the analysis for the storage involved.

## Contract

- **Must:** preserve the existing identity and byte-range answers. Only refine a
  `MayAlias` between different roots when both addresses carry an explicit
  ordinary, bounds-checked numeric array-element proof and the memory access
  matches the declared element storage type.
- **Must:** signed/unsigned variants of the same width remain compatible.
  Byte, bit, pointer, vector, opaque aggregate, and unknown accesses remain
  potentially aliasing. Distinct supported scalar storage shapes may be
  disjoint only under the explicit proof above.
- **Must:** never infer the proof from a GEP's scaling type, a load/store type,
  a BYREF parameter, a raw or far pointer, or a byte-backed aggregate.
  UNION, DIM AT, FIELD, LSET and explicit pointer dereferences do not establish
  this proof; an unmarked access may overlap a marked one.
- **Should:** preserve the proof only where source lowering can establish it;
  unproven descriptor or index lifetimes, unchecked indices, shared/captured
  dynamic storage and paged/absolute arrays are excluded.
- **Could:** preserve more facts across IR rewrites if those rewrites can
  re-establish the complete proof.
- **Won't:** infer allocation-site independence (O0263), change pointer
  arithmetic, or adopt C strict-aliasing rules.

## Observable behaviour

Given two independently addressed checked ordinary numeric elements with
incompatible storage types, when the shared alias analysis cannot otherwise
disambiguate their roots, then it answers NoAlias in either order. Given a
compatible, unmarked, raw, aggregate or overlaid access, the type layer does
not refine the basic answer. Given known overlapping ranges, their address
relationship always takes precedence over type information.

## Reference model

[LLVM Language Reference — TBAA metadata](https://llvm.org/docs/LangRef.html#tbaa-metadata)
explains why opaque IR pointer/access types alone cannot prove disjointness.
PB uses a narrower source-derived contract rather than copying LLVM's
implementation or C/C++ aliasing assumptions. No external code or dependency
is required.

## Implemented boundary

Lowering attaches `CheckedArrayElementType` to the final byte-offset GEP for
checked ordinary numeric array elements. Shared, captured, parameter and
whole-array descriptor uses are excluded conservatively. The existing alias
query uses the fact only when both accesses match their declared type and their
roots differ; existing consumers (MemorySSA, redundant memory and loop analysis)
need no separate type rules. Rebuilt GEPs may discard this optional precision.
Unchecked accesses and deliberate overlays remain outside the type layer.
