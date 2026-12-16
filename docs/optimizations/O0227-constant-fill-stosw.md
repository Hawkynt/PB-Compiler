# O0227 — Constant array fill → `REP STOSW`

| | |
|---|---|
| **Status** | ✅ Implemented on the IR path |
| **Stage** | IR middle end + DOS runtime |
| **Source** | `Ir/Passes/LibraryCallRecognition.WordFill.cs`, `Runtime/DosRuntime.Memory.cs` (`rt_memfill16`), `Backend/RuntimeAbi.cs` |
| **Verified by** | `O0227WordFillRecognitionTests`, `O0227ConstantFillTests` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Split from** | [O0020](O0020-idiom-replacement.md) (which is now the empty-loop closed form) |

## What it is

A constant-trip `FOR` loop whose body stores a **constant** into an array
element indexed by the bare counter is a block fill, and the 8086 has an
instruction for that.

The DOS IR pipeline recognizes a counted loop over ordinary near word storage and replaces it with a segmented word-fill runtime call. A byte memset is not equivalent to an arbitrary word pattern (for example `&H1234`). Hosted and non-x86 targets retain their existing lowering.

## Sample

```basic
$OPTIMIZE SPEED
DIM a%(0 TO 99), i%
FOR i% = 0 TO 99
  a%(i%) = 7
NEXT
```

## Without / with

```asm
    ; without: 100 iterations of compare, index, scale, store, increment

    mov     bx, ds           ; with (SS for a stack array)
    lea     di, [a]
    mov     cx, 0064h
    mov     ax, 0007h
    call    rt_memfill16     ; kernel below
    ; the counter's end value is now the constant 0064h

rt_memfill16:
    push    es
    mov     es, bx
    cld
    rep     stosw
    pop     es
    ret
```

Under `$CPU 80386` the same fill widens to `REP STOSD` with the 16-bit value
broadcast into both halves of EAX ([C0001](C0001-386-codegen.md)).

## Requirements and observable behavior

- **Must:** Given a terminating constant-trip, ascending unit-step loop with a
  single constant 16-bit store into contiguous compiler-owned near array storage,
  when optimized for speed on DOS, then emit a word fill and preserve the exact
  array contents, untouched neighbors and final counter.
- **Must:** Given an unproven extent, wrap, side entry or exit, extra observable
  effect, dynamic/far destination or non-contiguous store, then retain the
  original loop. Bounds and numeric traps must not disappear.
- **Must:** Given optimization disabled or a non-SPEED objective, then do not
  introduce the word-fill operation.
- **Should:** Given an odd number of words on 386+, broadcast the pattern into
  EAX, fill pairs with STOSD and write precisely one word of tail.
- **Could:** Extend recognition to descending or non-unit-step loops separately.
- **Won't:** Change the hosted IR ABI or treat an arbitrary word as a repeated byte.

The iterates are simulated exactly like the generic loop engine; every byte
offset must be in the static object's extent and advance by two. The counter
is left on its increment-then-test end value. The runtime uses the existing
segmented-pointer ABI, preserving ES and honoring the forward string direction.

Reference: [Intel instruction-set reference: STOS](https://intel.github.io/SDM/instruction/STOS-STOSB-STOSW-STOSD-STOSQ.html).
Only instruction semantics are used; implementation is original repository code.
