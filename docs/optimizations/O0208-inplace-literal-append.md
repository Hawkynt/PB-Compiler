# O0208 — In-place literal append

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR middle end + string runtime |
| **Source** | `Ir/Passes/StringAppendInPlace.cs` → `rt_str_append_lit` → `rt_strcatlit` |
| **Gate** | `--optimize` |
| **Verified by** | IR tests use it as a fixture |
| **Split from** | [O0009](O0009-string-temp-economy.md) |

## What it is

`s$ = s$ + "literal"` calls `rt_strcatlit`, which — when `s# O0208 — In-place literal append

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR middle end + string runtime |
| **Source** | `Ir/Passes/StringAppendInPlace.cs` → `rt_str_append_lit` → `rt_strcatlit` |
| **Gate** | `--optimize` |
| **Verified by** | IR tests use it as a fixture |
| **Split from** | [O0009](O0009-string-temp-economy.md) |

## What it is

`s$ = s$ + "literal"` calls `rt_strcatlit`, which —  has spare capacity or is the **topmost**
heap block and there is room under the `$STRING` cap — appends the literal's
bytes straight after `s$`'s data and grows the block in place, keeping the
**same handle**.

A literal needs no heap temp, so `s$` stays topmost across loop iterations: an
O(n) build loop costs O(n) in total instead of recopying the whole string at
every append.

## Sample

```basic
DIM s$, i%
FOR i% = 1 TO 1000
  s$ = s$ + "x"
NEXT
```

## Cost

| | allocations | bytes copied |
|---|---|---|
| without | 1 000 | ≈ 500 000 |
| with | 0 (after the first) | 1 000 |

## Why it is safe

When `s# O0208 — In-place literal append

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR middle end + string runtime |
| **Source** | `Ir/Passes/StringAppendInPlace.cs` → `rt_str_append_lit` → `rt_strcatlit` |
| **Gate** | `--optimize` |
| **Verified by** | IR tests use it as a fixture |
| **Split from** | [O0009](O0009-string-temp-economy.md) |

## What it is

`s$ = s$ + "literal"` calls `rt_strcatlit`, which — when `s# O0208 — In-place literal append

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | IR middle end + string runtime |
| **Source** | `Ir/Passes/StringAppendInPlace.cs` → `rt_str_append_lit` → `rt_strcatlit` |
| **Gate** | `--optimize` |
| **Verified by** | IR tests use it as a fixture |
| **Split from** | [O0009](O0009-string-temp-economy.md) |

## What it is

`s$ = s$ + "literal"` calls `rt_strcatlit`, which —  has spare capacity or is the **topmost**
heap block and there is room under the `$STRING` cap — appends the literal's
bytes straight after `s$`'s data and grows the block in place, keeping the
**same handle**.

A literal needs no heap temp, so `s$` stays topmost across loop iterations: an
O(n) build loop costs O(n) in total instead of recopying the whole string at
every append.

## Sample

```basic
DIM s$, i%
FOR i% = 1 TO 1000
  s$ = s$ + "x"
NEXT
```

## Cost

| | allocations | bytes copied |
|---|---|---|
| without | 1 000 | ≈ 500 000 |
| with | 0 (after the first) | 1 000 |

## Why it is safe

 is **not** topmost and lacks spare capacity the routine falls back to the exact `StrMem` +
`StrCat` path, so the resulting string and the heap state are identical either
way — only the allocation count differs. [O0294](O0294-string-builder-recognition.md) adds
opportunistic geometric growth and capacity reclamation on compaction. The `$STRING` cap is checked before any
in-place growth.
