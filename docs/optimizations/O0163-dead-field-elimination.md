# O0163 — Dead field and component elimination

| | |
|---|---|
| **Status** | ✅ Implemented — private fixed records/arrays; dynamic, nested, managed and external layouts stay conservative |
| **Source** | [`DeadFieldElimination`](../../PowerBasic.Compiler/Ir/Passes/DeadFieldElimination.cs), [`IrLowering.RecordLayouts`](../../PowerBasic.Compiler/Ir/IrLowering.RecordLayouts.cs) |
| **Tests** | [`DeadFieldEliminationTests`](../../PowerBasic.Compiler.Tests/Ir/DeadFieldEliminationTests.cs) |
| **Stage** | Whole-program analysis |
| **Related** | [O0023](O0023-dead-global-elimination.md), [O0059](O0059-scalar-replacement.md), [P0003](P0003-bss.md) |

## The idea

[O0023](O0023-dead-global-elimination.md) removes a whole global nothing reads.
The same argument applies **per field** of an internal, non-escaping `TYPE`, and
per component of an array of such types: a field that no reachable code reads
costs storage in every instance and a store at every write.

For an array of 10 000 records, dropping one unread `LONG` field saves 40 KB.

## Applies to

```basic
TYPE Particle
  x AS INTEGER
  y AS INTEGER
  debugId AS LONG            ' written at creation, never read
END TYPE
DIM p(0 TO 9999) AS Particle, i%
FOR i% = 0 TO 9999
  p(i%).debugId = i%
NEXT
```

## Without optimization

40 000 bytes of storage and 10 000 stores for a field nothing reads.

## With optimization

The field is removed from the layout, the stores disappear, and the record
shrinks from 8 bytes to 4 — which also halves the array's memory traffic.

The early IR middle end implements this for private fixed numeric records and
fixed arrays of such records when the complete type group has proven accesses.
Private procedure STATIC records and fixed STATIC arrays are eligible when
an owned global storage layout is available; a type group with such storage
is retained on independently laid-out targets such as DOS.
It preserves source-level type metadata and declines unproven layouts rather
than changing a shared or external ABI. Array indices must be protected by the
original bounds checks or proven in range by scalar SSA range analysis; an
unchecked out-of-range index may alias other storage and must not be rescaled.
Dynamic arrays, nested or managed
fields, externally or separately laid-out globals and record parameters remain conservative
limitations. The `O0163.BAS` vintage differential fixtures opt into raw byte comparisons
with both optimizer modes in the original dialect, and agree with every
available vintage toolchain.

## What it needs

- The **escape** condition is strict: the type must not be written to a file
  (`GET`/`PUT`), passed to an external unit, `LSET`/`FIELD`-mapped, overlaid via
  `DIM … AT`, addressed with `VARPTR`, or reached from inline asm — any of which
  makes the layout observable.
- Per-field read classification, exactly like
  [O0023](O0023-dead-global-elimination.md)'s: an occurrence is a read unless it
  is precisely the target of a top-level assignment.
- Layout recomputation, which the `pb36` layout control
  (`PACKED`/`ALIGN`/`AT`) must be allowed to veto.

## Acceptance contract

- **Must:** identify unread fields across all instances of a record type in a
  closed compilation. A load in any instance keeps the corresponding field
  in every instance. Remove write-only storage and stores; keep evaluation of
  their operands, including calls and armed error checks, observable.
- **Must:** update all retained field offsets, allocation sizes and array
  element strides together, only for checked or proven in-range array accesses. Keep the original bound type and its source
  semantics intact. Do not change explicit PACKED, ALIGN, SIZE or AT layouts.
- **Must:** decline a type if any instance or derived address can escape, or
  if its layout or accesses cannot be proved. This includes file transfers,
  raw memory access, external calls receiving an address, unions, captures
  and inline assembly.
- **Should:** optimize fixed-size arrays with runtime subscripts, including
  nonzero lower bounds, and multiple private instances across procedures.
  Include private STATIC storage when the target owns the global layout.
- **Could:** extend the proof to dynamic/segmented storage, nested aggregates,
  managed fields and separately laid-out globals when their complete
  representation and lifetime are available.
- **Won't:** change the public ABI, optimize unoptimized builds, or infer a
  layout from coincidentally adjacent byte accesses alone.

### Observable scenarios

Given two private records of the same type and a field read from either,
when the middle end compacts the type, then that field is retained in both
and a write-only field disappears from both.

Given a fixed array of records with a write-only field between live fields,
when the middle end compacts it, then the allocation and every element
stride shrink and the trailing live field moves to its new offset.

Given an assignment to an unread field whose value or subscript invokes a
function, when the store is removed, then the invocation and any observable
checks still execute.

Given an address-taken, explicitly laid out or externally observable record,
when optimization runs, then no field or stride of its type is rewritten.

Given the same program in either optimizer mode, when it runs, then its
observable bytes are unchanged.

The implementation is derived from this specification and the existing IR
use-def/aggregate analysis; the LLVM pass documentation
(https://llvm.org/docs/Passes.html, scalar replacement and dead-store
elimination) is conceptual reference material only. No external code is
copied or required.
