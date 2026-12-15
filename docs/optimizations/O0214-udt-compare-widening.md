# O0214 — Whole-UDT compare widening

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR lowering + x86-16 instruction selection + DOS runtime |
| **Source** | `Ir/IrLowering.cs` — `LowerUdtComparison`; `Semantics/PbType.cs` — `UdtType.HasDynamicStringHandles`; `Backend/InstructionSelector.cs` — `SelectRuntimeCall`; `Backend/RuntimeAbi.cs` — `WordMemoryCompare`; `Runtime/DosRuntime.Memory.cs` — `rt_memcmp_words` |
| **Gate** | `--optimize` |
| **Verified by** | `PowerBasic.Compiler.Tests/Backend/BackendRuntimeCallTests.cs` — `Select_GivenRecordLayoutAndOptimization_ThenUsesTheEligibleCompareKernel`, `Select_GivenNestedHandleArray_ThenKeepsTheByteKernel`, `Execute_GivenEvenRecords_WhenFirstOrLastByteDiffers_ThenEqualityAndInequalityAgree`, `Runtime_GivenWordCountAndSegmentedRecords_ThenPreservesByteOrderAndSegments`; `tests/diff/DIFF23.BAS` |
| **Split from** | [O0015](O0015-udt-zero-cost.md) (which is now the block copy) |

## What it is

The PowerBASIC 3.1 whole-value `=`/`<>` comparison of two `TYPE` values is a
memory compare. For an even byte size it runs `REPE CMPSW` — half the iterations
of `REPE CMPSB`.

The IR continues to use `rt_mem_compare`, so the related
`Ir/Passes/AggregateBlockScalarization.cs` can still replace the comparison with
per-field comparisons when it proves the complete layout. For surviving calls,
lowering records a handle-free layout hint; optimized x86-16 selection passes the
word count to `rt_memcmp_words`. The portable backends keep their original ABI.
The word kernel shares the byte kernel's segment restoration and, on mismatch,
rechecks only the mismatching word's two bytes to preserve the three-way result.

## Requirements (MoSCoW)

- **Must:** with optimization enabled, a surviving whole-record equality or inequality
  of a positive, even, 16-bit-representable byte extent without dynamic-string handles
  selects an 8086-safe word comparison. Count every storage byte, including padding.
- **Must:** odd, zero, oversized or unproven extents, records containing dynamic STRING
  or FLEX handles (including nested fields), and optimization-off retain the byte path.
- **Must:** preserve both segmented addresses, restore DS/ES and preserve the original
  three-way byte-order result even if the IR result acquires an ordering consumer.
- **Should:** leave the existing aggregate scalarization and portable runtime ABI intact.
- **Won't:** introduce DWORD comparisons, string-content comparison, or new dependencies.

## Observable behavior

- Given two even-sized records, when optimized selection retains their block comparison,
  then it calls the word kernel; equal bytes return zero and a mismatch in either byte
  of any word returns nonzero, including a mismatch in the last word.
- Given an odd record or one containing a dynamic-string handle, or optimization off,
  when selection retains the comparison, then it calls the original byte kernel.
- Given a word mismatch whose numeric word order differs from byte order, when the
  widened kernel compares it, then it recovers the first unequal byte's ordering.

Instruction semantics: Intel 80386 Programmer's Reference Manual,
[REP/REPE](https://pdos.lcs.mit.edu/6.828/2018/readings/i386/REP.htm).
The implementation reuses the repository assembler and segmented runtime ABI;
no external implementation code is imported.

## Sample

```basic
TYPE Point
  x AS INTEGER
  y AS INTEGER
END TYPE
DIM a AS Point, b AS Point
IF a = b THEN PRINT "same"
```

## Without / with

```asm
    mov     cx, 0004h        ; without: 4 byte comparisons
    repe    cmpsb

    mov     cx, 0002h        ; with: 2 word comparisons
    repe    cmpsw
```

## Why it is safe

Comparing the same bytes in wider units yields the same equality answer; only
equality/inequality is exposed by the language, so the *ordering* difference
between byte-wise and word-wise comparison is unobservable at source level. The
kernel nevertheless recovers the first unequal byte's ordering to preserve the
IR runtime contract. Odd sizes and types embedding dynamic-string handles keep
the byte path.
