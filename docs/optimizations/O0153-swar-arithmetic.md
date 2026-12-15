# O0153 — SWAR packed arithmetic

| | |
|---|---|
| **Status** | ✅ Implemented (constant-trip near byte loops) |
| **Stage** | IR middle end + DOS runtime |
| **Source** | `Ir/Passes/PackedLoopVectorization.cs`, `Ir/Passes/PackedLoopVectorization.Swar.cs`, `Runtime/DosRuntime.Swar.cs`, `Backend/RuntimeAbi.cs` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED`, at least eight byte iterations |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/SwarPackedArithmeticTests.cs`, `PowerBasic.Compiler.Tests/CodeGen/SwarPackedArithmeticExecutionTests.cs`, `PowerBasic.Compiler.Tests/Runtime/SwarRuntimeTests.cs` |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0137](O0137-load-widening.md), [O0154](O0154-swar-search.md) |

## The idea

**SIMD Within A Register**: use ordinary integer registers as packed lanes when
no SIMD unit exists. A 16-bit register holds two bytes; a 32-bit register (386+)
holds four. Addition works lane-wise as long as carries cannot cross a lane
boundary — which is arranged by masking, or guaranteed by a range proof.

This is the technique that brings vectorization to the **8086 and 286**, where
MMX is decades away. It is not exotic: masking off the high bit of each lane,
adding, and correcting is a well-known trick, and for `AND`/`OR`/`XOR` there is
no correction at all — bitwise operations are already perfectly lane-parallel.

## Applies to

```basic
DIM i%, a(0 TO 999) AS BYTE, b(0 TO 999) AS BYTE, c(0 TO 999) AS BYTE
FOR i% = 0 TO 999
  c(i%) = a(i%) XOR b(i%)        ' bitwise: no carries at all
NEXT
```

## Without optimization

One byte load, one `XOR`, one byte store per element.

## With optimization

```asm
    mov     ax, [bx]         ; two bytes
    xor     ax, [si]         ; both lanes at once, no correction needed
    mov     [di], ax
```

Two elements per iteration on an 8086; four under `$CPU 80386`. The actual
kernel uses the existing DOS ABI (DI = destination, BX = left, SI = right,
CX = count); it returns after processing the scalar remainder.

## Legality and fallback

- The **lane-isolation proof**: for `AND`/`OR`/`XOR`/`NOT` it is free; for
  `+`/`-` the carry must be shown not to cross, which uses a mask-and-
  correct sequence (a future alternative is the range facts from
  [O0016](O0016-value-fact-analysis.md)).
- A proven affine byte offset across the entire trip, within ordinary near
  byte storage. Unaligned x86 accesses are legal; the scalar tail prevents over-read.
  Shifted overlapping source/destination ranges remain scalar.
- PowerBASIC's promotion of byte addition/subtraction to floating point is
  recognized only for two exactly converted byte inputs and an immediate rounded
  byte store. These integer-valued results fit the floating significand and
  the native store's low-byte semantics; arbitrary floating operations stay scalar.
- Byte-order care: the low lane is the low address, so the packed result must be
  stored back in the same orientation.

## Acceptance contract

- **Must:** with speed optimization on, replace an observable constant-trip, unit-stride
  byte-array loop for AND, OR, XOR, NOT, wrapping addition or subtraction with a DOS
  packed-byte kernel. Use two lanes on 8086/286 and four on 386+; no SIMD is required.
- **Must:** preserve each low eight-bit result independently, including carries and
  borrows, signed byte bit patterns, the final counter and any odd tail. Only widen
  ordinary near storage with provably in-range contiguous accesses and no harmful
  destination/source overlap. Keep checked, unsupported or uncertain loops scalar.
- **Should:** reuse the existing packed-loop recognizer and runtime calling convention.
- **Could:** use range facts to omit correction in future.
- **Won't:** version unknown aliases or implement reductions, multiply, search or SIMD
  gather/scatter here.

Given two byte arrays containing high-bit values and adjacent lanes that overflow or
borrow, when a qualifying loop runs with speed optimization, then every resulting
byte and the final loop counter equal the scalar execution. Given an odd length,
the final byte is handled without touching a following byte. Given shifted overlapping
ranges or an unproven address, the original scalar loop remains.

### Lane arithmetic

For each packed word, let H be the repeated 0x80 mask and L the repeated 0x7f
mask. For addition, add the two low-seven-bit fields and XOR the original high-bit
parity back in. The low fields sum to at most 254, so no carry can leave a byte.
For subtraction, set every minuend high bit before subtracting the low seven bits
of the subtrahend. Each guarded field is at least 128, so no borrow can leave it.
XOR the result with the original high-bit parity and H to restore the desired high
bits. Bitwise operations require no correction. x86 stores the low byte at the
lowest address, and wide unaligned accesses are permitted on these DOS targets
provided the entire access is within the object.

References: [SWAR arithmetic proposal](https://discourse.llvm.org/t/rfc-simd-within-a-register-swar-loop-vectorization/74179)
and [Intel 80386 Programmer's Reference Manual, section 17.1](https://www.ardent-tool.com/CPU/docs/Intel/386/manuals/prref386/s17_01.htm).
Only mathematical identities and documented instruction semantics are used; no
third-party implementation is incorporated.
