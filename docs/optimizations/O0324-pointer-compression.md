# O0324 — Pointer compression

| | |
|---|---|
| **Status** | ✅ Implemented for private, proven same-region IR pointer storage |
| **Stage** | Whole-program data layout |
| **IR** | ✅ `Ir/Passes/DataLayoutTransforms.cs` — compresses private typed pointer arrays and exact packed pointer fields with bounded region provenance; zero represents null and other values encode `index + 1` |
| **Verified by** | `PointerCompressionTests`, `PointerFieldCompressionTests`, `DataLayoutTransformsTests`, `CBackendTests.Emit_GivenPrivatePointerField_ThenDereferenceAndNullMatchOracle` |
| **Related** | [O0323](O0323-structure-packing-by-range.md), [O0057](O0057-storage-narrowing.md), [docs/FORMATS.md](../FORMATS.md) |

## The idea

When every object a pointer can address lies inside a **bounded region**, the
pointer can be stored as a narrower offset or index into that region and widened
only when dereferenced.

On x86-16 this is unusually concrete: a far pointer is 4 bytes (segment +
offset), but if the target is always inside one known segment — the string heap,
the array heap, a single data segment — the segment half is redundant and a
2-byte near offset does the same job. Halving every stored pointer in a large
structure is a real memory saving on a 640 KiB machine.

## Applies to

```basic
TYPE Node
  next AS LONG POINTER       ' 4 bytes, but always into the same segment
  value AS INTEGER
END TYPE
```

## What it needs

- A proof that every value stored into the field points into the known region —
  which is a points-to question ([O0263](O0263-allocation-site-alias.md)).
- Widening on dereference, and correct handling of the null representation.
- `VARPTR32`/`STRPTR32` and any pointer that escapes to an external unit must
  keep the full form.

The IR array encoding reserves zero for null and stores a non-null element index
as `index + 1`. This is slightly more arithmetic than reserving `65535`, but it
preserves the language/runtime invariant that zero-initialized pointer storage is
null. The largest compressible region index is therefore `65534`. Byte GEPs encode a byte displacement; typed GEPs encode an element index, retaining the scale at reconstruction.

For packed byte buffers, the pass uses the actual pointer type on memory instructions, not a guessed source field type. Every reachable storage use must be classified. It recovers exact, non-overlapping fields from constant or affine byte offsets, proves each address and remapped address in bounds, and rebuilds the record at the smaller stride. A mixed or unproven pointer field makes the whole record decline. A region allocation must dominate every reconstructed load.

The production DOS path has near pointers and does not supply wider target layout facts; the optimization is not active there. Source UDT pointer fields outside the IR lowering subset retain their existing direct-backend behavior. Wider-target source lowering and dialect-wide oracle verification remain separate from the IR transformation.

## Requirements

- **Must:** Compress private fixed-size typed pointer arrays and packed byte buffers whose pointer fields are explicitly identified by full-width pointer loads and stores, with no overlapping or unaccounted-for memory access. Each compressed field may have its own region. No inference from integer bit patterns or field names.
- **Must:** Prove every non-null stored value is a GEP into the same bounded, entry-dominating allocation, with a consistent element scale and an index in `0..65534`; reject unknown bases, out-of-bounds indices, address-space changes, escapes of the storage, and inconsistent access types. The region must not be the storage being rewritten.
- **Must:** Preserve zero as null, widen before all uses (including calls and returns), preserve other fields, and preflight all access rewrites before editing IR. Require explicit pointer width greater than 16 bits; do not infer far-pointer semantics from a near pointer.
- **Should:** Handle constant field offsets and affine record-array offsets where the arithmetic and bounds are proven. Leave unproven layouts unchanged.
- **Could:** Extend the points-to proof to additional region roots and pointer-producing expressions.
- **Won't:** Change the source ABI, compress exposed UDT layouts or integer VARPTR32/STRPTR32 results, or enable this pass on the current 16-bit near-pointer production path. Source pointer-field forms that currently decline IR lowering continue to use their existing backend; do not invent a new far-pointer representation.

## Observable behavior

- Given private storage with same-region pointer writes and reads, when the wider-target pass runs, then each eligible pointer cell occupies two bytes and loads reconstruct the original pointer (or null).
- Given a packed record with neighboring scalar fields, when an eligible pointer field shrinks, then every access is remapped consistently and neighboring scalar values are preserved.
- Given overlapping, escaping, out-of-bounds, mixed-region or otherwise unproven access, when the pass runs, then the affected storage is not rewritten.
- Given a target with 16-bit pointers, when the pass runs, then it makes no change.

## References

- [V8 pointer compression](https://v8.dev/blog/pointer-compression): region-relative representation and compression at the storage boundary.
- [LLVM GEP documentation](https://llvm.org/docs/GetElementPtr.html): distinction between address calculation and memory access, and object bounds.

The implementation is original and uses the existing PB-Compiler IR and range analysis; no external implementation code or dependency is imported.
