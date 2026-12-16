# O0011 — Literal overlap pooling

| | |
|---|---|
| **Status** | ✅ Implemented — exact dedup, containment and partial prefix/suffix overlap |
| **Stage** | Final shared IR literal layout, after string folding |
| **Source** | `Ir/Passes/LiteralPooling.cs`, owned by `IrMiddleEndPipeline` |
| **Tests** | `LiteralPoolingTests`, `CBackendTests`, `tests/diff/LITPOOL.BAS` via `scripts/run-diff-tests.sh` |
| **Gate** | `--optimize` |
| **Related** | [O0009](O0009-string-temp-economy.md), [P0006](P0006-header-squeeze.md) |

## What it is

Identical string literals are interned during lowering, even without optimization.
The optimized middle end additionally visits eligible literals longest first and
replaces contained globals with a host pointer plus a byte offset. Explicit lengths
remain unchanged, including when the smaller literal starts at offset zero.
`"World!"` is a slice of `"Hello, World!"`, and so is `"lo, W"`. Unoptimized,
distinct literals retain separate byte arrays.

Both production pipeline runners apply this final transform, so C and LLVM receive
the same shared bytes as native targets. The BASIC writer reconstructs the exact
slice using its offset and length. The x86-16 selector accepts constant byte offsets
for literal-address runtime arguments. This is an IR optimization, not a request
for the host C compiler to merge arrays. Native image layout still packs literals
created outside the IR, such as runtime-owned strings.

After the initial longest-first containment layout, partial overlaps are packed in
both directions. For each remaining pool, choose the greatest byte saving against
previous pools (ties follow their stable order, then prefer the existing pool as
prefix). Repeat against the remaining pools after each merge, including containment
created across a join. Only positive savings are accepted; a newly grown pool must
fit within 65,535 bytes, preserving the shared 16-bit layout limit. The pass is a
deterministic greedy heuristic, not a globally minimal superstring solver.

Plan the final byte layout before rewriting any uses. Reuse an unchanged host;
otherwise replace it with a fresh, non-interned global after removing its original
interned entry. Every original literal resolves directly to its first matching byte
slice in the final host, never through nested GEPs. The return value counts the net
number of globals removed. General constant-data merging (O0285) remains separate
and deliberately excludes string globals.

Because every use site supplies its own length, any slice of the pool is a valid
literal address — no terminator is needed and no copy is made.

## Sample

```basic
PRINT "Hello, World!"
PRINT "World!"
PRINT "lo, W"
```

## Without the optimizer

Three independent pool entries — 13 + 6 + 5 = 24 bytes:

```
lit0:  db "Hello, World!"
lit1:  db "World!"
lit2:  db "lo, W"
```

## With the optimizer

One entry, 13 bytes; the other two are offsets into it:

```
lit0:  db "Hello, World!"
       ; lit1 = lit0+7, len 6
       ; lit2 = lit0+3, len 5
```

```asm
    mov     dx, offset lit0
    mov     cx, 000Dh
    call    rt_print_str
    mov     dx, offset lit0 + 7
    mov     cx, 0006h
    call    rt_print_str
    mov     dx, offset lit0 + 3
    mov     cx, 0005h
    call    rt_print_str
```

## Partial overlap example

Given `"ABCDEF"`, `"DEFGHI"` and `"GHIX"`, the optimized pool contains
`"ABCDEFGHIX"` (10 rather than 16 bytes), with offsets 0, 3 and 6. The
original lengths 6, 6 and 4 do not change. With optimization disabled all three
remain distinct.

## Equivalent BASIC

```basic
DIM base$
base$ = "Hello, World!"
PRINT base$
PRINT MID$(base$, 8, 6)
PRINT MID$(base$, 4, 5)
```

…except that no copy is made and `base$` occupies no heap.

## Why it is safe

Both host and contained globals must have only proven read-only uses: declaration
calls to `rt_print_str`, `rt_fprint_str`, `rt_str_const`, or `rt_str_append_lit`,
with an explicit constant length within the original byte vector. Those routines
read or copy the supplied bytes; they do not expose the source address. A defined
function with the same name is not assumed to satisfy that contract.

Stores, pointer comparisons, unknown calls, dynamic or invalid lengths, other
pointer uses, and empty payloads are not pooled. Opaque inline assembly disables
the transform for the module. Bytes are compared directly, including embedded NULs
and high-bit bytes; no encoding conversion or terminator is involved. More general
read-only/escape proofs, including calls to defined portable-runtime bodies, remain
outside this conservative slice.

## Acceptance requirements (MoSCoW)

- **Must:** given eligible literals with a nonempty suffix/prefix match, when optimized,
  then they share the matching bytes in either direction and every original read yields
  exactly its original bytes and length. Given a chain or bridge, the final addresses
  refer directly to the final host. Given no overlap, unsafe use or disabled optimization,
  storage remains separate (apart from existing exact interning).
- **Must:** preserve binary payloads, bounded lengths, use lists, interning and repeat-run
  stability. Do not introduce an offset outside the shared 16-bit pool limit.
- **Should:** preserve the existing containment host and deterministic ordering; prefer
  larger savings when selecting an overlap. Test every advertised dialect in both modes,
  and compare file output against each available historical oracle in both modes.
- **Could:** improve the packing heuristic if measurement warrants it.
- **Won't:** solve the optimal superstring problem, merge escaping pointers, extend the
  runtime proof, or alter the native/hosted pipeline routing.

The repository's `ConstantDataMerging` already implements byte suffix/prefix matching;
reuse that primitive. The general greedy superstring approach is described by Tarhio
and Ukkonen, [A greedy approximation algorithm for constructing shortest common
superstrings](https://doi.org/10.1016/0304-3975(88)90167-3) (1988). No external
implementation code is incorporated.

`LiteralPoolingTests` checks production routing for every target, native COM/MZ
execution, BASIC round-tripping, bounded consumer slices, binary bytes, unsafe uses,
idempotence, and re-interning after removal. `CBackendTests` builds and executes the
generated C: `"Hallo"` and `"World"` share `"Hallo World"`, leaving 15 rather than
25 stored bytes when `"Test"` is also printed.
