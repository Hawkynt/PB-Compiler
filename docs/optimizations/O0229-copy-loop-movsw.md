# O0229 — Array copy loop → `REP MOVSW`

| | |
|---|---|
| **Status** | ✅ Implemented for proven disjoint static word arrays |
| **Stage** | IR middle end + DOS runtime |
| **Source** | `Ir/Passes/LibraryCallRecognition.cs`; `Runtime/DosRuntime.Memory.cs` — `rt_memcpy` |
| **Verified by** | `LibraryAndMemoryIdiomTests.WordCopy_GivenCountedRanges_ThenOnlySafeCopiesBecomeMemcpy`; `BackendDialectDifferentialTests.Run_GivenWordArrayCopy_ThenBothModesPreserveContentsAndCounter` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Split from** | [O0020](O0020-idiom-replacement.md) |

## What it is

`FOR i = lo TO hi : dst(i) = src(i) : NEXT` over two **distinct** 16-bit arrays
is a block move, including the near/far segment dance, with the counter's end
value preserved.

## Requirements (MoSCoW)

- Must: recognize a positive unit-step counted copy of 16-bit integers between
  distinct compiler-owned arrays, with constant bounds and no additional effects.
  Prove both byte ranges in bounds, contiguous and free of arithmetic wrap.
  Preserve the final SSA counter value when it is read after the loop.
- Must: leave uncertain aliasing, empty/descending loops, bounds checks that
  cannot be removed, side exits and extra effects unchanged.
- Should: handle nonzero lower bounds, sign extension and scaled byte GEPs.
- Could: specialize short copies using the existing scalar memory cost policy.
- Won't: infer non-overlap for dynamic, absolute or parameter arrays.

Given a provably safe loop, when SPEED optimization recognizes it, then the
IR contains one nonvolatile `llvm.memcpy` of twice the trip count in bytes,
with both starting offsets correct. The DOS segmented ABI passes DS/SS-derived
segments to `rt_memcpy`; optimized pre-386 copies use MOVSW plus any odd byte,
and 386+ retains the existing wider path. Small copies may scalarize.

Given an unproven range or storage identity, when recognition runs, then
the original loop remains intact. Given either optimizer mode, execution
must preserve the destination, untouched elements and the final counter.

Semantic reference: [LLVM memcpy](https://llvm.org/docs/LangRef.html#llvm-memcpy-intrinsic).
The implementation extends the existing in-tree matcher; no external code is reused.

## Sample

```basic
$OPTIMIZE SPEED
DIM src%(0 TO 99), dst%(0 TO 99), i%
FOR i% = 0 TO 99
  dst%(i%) = src%(i%)
NEXT
```

## Without / with

```asm
    ; without: 100 iterations of index, scale, load, store

    push    ds               ; with
    pop     es
    lea     si, [src]
    lea     di, [dst]
    mov     cx, 0064h
    rep     movsw
    mov     word ptr [i], 0064h
```

## Why it is safe

The arrays must be **distinct**, with in-bounds contiguous ranges. The affine
index must advance exactly one word per iteration, with no wrap. Unknown
storage identity, noncontiguous ranges and extra effects decline recognition. Under `$CPU
80386` the move widens to `REP MOVSD` with a byte tail.
