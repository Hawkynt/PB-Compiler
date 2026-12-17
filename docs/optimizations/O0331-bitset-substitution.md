# O0331 — Bitset substitution

| | |
|---|---|
| **Status** | ✅ Implemented — private fixed-size INTEGER arrays with proven sub-byte domains |
| **Stage** | Whole-program data layout |
| **Source** | `Ir/Passes/BitsetSubstitution.cs` |
| **Gate** | `--optimize` |
| **Verified by** | `DataRepresentationOptimizationTests`, `BitsetSubstitutionTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0155](O0155-bit-plane-transformation.md), [O0323](O0323-structure-packing-by-range.md), [O0099](O0099-bit-test-dispatch.md) |

## The idea

An array of Booleans stored one element per INTEGER wastes 15 bits out of 16.
Pack a proven small value domain into byte-addressable fields without changing
the logical INTEGER values observed by the program.

## Requirements

- **Must:** preserve every original 16-bit value, including initial zero,
  signed Boolean -1, and all values in the proven store interval. Preserve
  neighboring elements, including across byte boundaries.
- **Must:** select the smallest signed or unsigned field among 1, 2 and 4 bits
  that contains the complete domain. Use the existing SSA range proof for
  computed stores; decline unknown or wider domains.
- **Must:** cover zero-initialized globals and private entry-block allocations
  whose first accesses are dominated by an exact whole-array initialization.
  Keep the original layout for escaping addresses, opaque functions, unknown
  initialization, incompatible access widths and unaligned byte offsets.
  The DOS native pipeline retains source-bound global and STATIC layouts:
  the direct emitter allocates these cells independently of the IR. Global
  packing also declines modules containing opaque inline assembly.
- **Must:** preserve exact non-volatile full-array byte fills of 0 or 255
  (logical 0 or -1); decline partial, volatile or other byte fills and unknown
  bulk operations. Padding bits are not observable.
- **Should:** decline packing when estimated access overhead outweighs saved
  bytes; give repeated loop accesses and speed optimization greater weight.
- **Could:** support more storage classes when their lifetime, initialization
  and address-use contracts can be established.
- **Won't:** change externally observable layouts, dynamic/escaping arrays,
  or introduce new runtime dependencies.

## Representation and behavior

For field width w, a byte holds 8/w elements. Element i occupies bits
(w * (i mod (8/w))) through the next w-1 bits in byte floor(i / (8/w)).
The encoded value is the low w bits of the original word. Reads extract and
zero- or sign-extend the field to the original word; writes clear only that
field and merge its new bits. Signed one-bit fields retain the existing
branch-free Boolean reconstruction. Storage is ceil(count / (8/w)) bytes.
Aligned raw byte GEPs and typed INTEGER element GEPs denote the same indices.

Given a private zero-initialized array with bounded stores, when optimized,
then its storage shrinks and reads return the original words. Given a local
with an explicit dominating initialization, the same rules apply independently
on every invocation. Given an unknown store, partial or volatile fill, escaped
address, or unprofitable access pattern, then no part of its layout changes.
Given a whole-array fill of all ones, then every logical element becomes -1
and the fill byte count shrinks with the allocation.

The cost model compares saved storage bytes against a conservative static
access charge (constant accesses cheaper than dynamic ones, stores more
expensive than reads); loop accesses are weighted and speed mode doubles the
charge. It is an estimate, not a measured cycle model.

## References

The implementation extends the existing IR pass independently using the
[LLVM language reference](https://llvm.org/docs/LangRef.html) for shift and
memset semantics and the [Arrow format](https://arrow.apache.org/docs/format/Columnar.html)
for the general byte-rounded bit-packed storage concept. No external
implementation code is reused.
