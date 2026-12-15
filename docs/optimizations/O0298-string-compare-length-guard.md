# O0298 — String comparison length guard

| | |
|---|---|
| **Status** | ✅ Implemented — equality length guard, word-wide ordering with byte mismatch resolution, and CPU-gated dword equality |
| **Stage** | Runtime + IR middle end |
| **Source** | `Runtime/DosRuntime.Strings.cs` — `EmitStrCmpEq`, `EmitStrCmpWide`; `CodeGen/CodeGenerator.Backend.cs` — `CalleeLabel`; `Ir/Passes/StringCompareEquality.cs` — `strcmpeq` |
| **Tests** | `CodeGen/StringCompareWideningTests.cs`, `CodeGen/OptimizerTests.cs`, `Ir/StringCompareEqualityTests.cs` |
| **IR** | ✅ `rt_str_compare` walks bytes to the first difference so it can say which string sorts first; `=` and `<>` never need that ordering, and unequal lengths settle it without reading a byte. The rewrite is a callee swap - same handles, same registers, same consumption - so it is sound when every result user only tests against zero, or when simplification has left the consuming call with no result users at all |
| **Related** | [O0181](O0181-empty-string-comparison.md), [O0180](O0180-string-length-caching.md), [R0003](R0003-string-engine.md) |

## Now

For `=` and `<>`, two strings of different lengths are unequal without examining a
byte. A dedicated runtime routine `rt_strcmpeq` (`EmitStrCmpEq`, `DosRuntime.Strings.cs`)
loads both descriptors and, when the lengths differ, returns "unequal" immediately —
turning the common negative case into two loads and a compare, where the full
`rt_strcmp` still `REPE CMPSB`s the common prefix before comparing lengths.
`IrLowering` spells a `=` / `<>` string comparison and an equality `SELECT CASE` arm
over a string subject (`CASE "quit"`) as `rt_str_compare` tested against zero, and
`StringCompareEquality` swaps such a call onto `rt_str_compare_eq`, which the x86
back end calls as `rt_strcmpeq`; it returns 0 (equal) / 1 (unequal), which the same
`je`/`jne` test reads, and consumes (frees) both operands exactly like `rt_strcmp`.
Ordering arms (`CASE IS < …`) keep the three-way ABI.

The IR pass also handles a comparison whose numeric answer became dead after
CFG/value simplification. String-runtime calls are consuming operations, so such a
call cannot simply be discarded: it still owns the two operand handles. Since
`rt_str_compare_eq` consumes those same handles in the same way, routing the dead
result is safe and avoids computing lexicographic ordering that nobody observes.
Any live ordering user still keeps `rt_str_compare`.

Once the lengths are known equal the content scan runs a **word at a time**: `SHR CX,1`
words through `REPE CMPSW`, then the single trailing byte when the length is odd. That is
half the REPE iterations of the byte scan, and it touches exactly `length` bytes — the
`length >> 1` words plus the odd byte — so a string ending at the last byte of the heap is
never read past. Using the flags of the wide comparison directly is sound **only for equality**: `CMPSW` compares little-endian
16-bit values, so on a mismatch its sign says which word is larger as a number rather than
which string sorts first (`"ba"` is 0x6162 and `"ab"` is 0x6261, ordering them backwards).
Ordering must resolve a differing word byte-wise, as described below.

**How much the widening actually saves depends on the bus, and neither half of that
is controlled here.** `REPE CMPSB` reads two bytes per iteration; `REPE CMPSW` reads
two words over half as many iterations. On an **8088** a word is two bus cycles, so
the traffic is identical (2n either way) and only the REP loop overhead is saved. On
a true 16-bit **8086** with word-aligned operands the traffic halves — but a string
at an odd address costs four extra clocks per access, which spends the gain. PB's
string heap does not align its allocations, so both cases occur.

The widening is never worse in instruction count and is a real win on aligned 16-bit
accesses; "half the REPE iterations" is the honest description, "twice as fast" is
not. Measured claims about it want a specific machine and a known alignment.

`rt_strcmpeq` is referenced only by the optimized pipeline, so the faithful build keeps the
full three-way compare for every comparison it makes (golden gate 250/250). Note it is not
*absent* from that image, though: dead-code trimming is a Tier 3 pass that runs under
`--optimize` only, so a `--dialect pb35` build carries the routine's bytes as unreferenced
dead code — measured, after this page previously claimed a "trimmed section". What the
faithful build keeps is the **call**, not the absence of the callee. Verified by a self-differential DOSBox run over equal, unequal
same-length, unequal different-length (the guard path), prefix (`"hello"` vs
`"hello world"`), empty and literal comparisons — all identical to `$OPTIMIZE OFF` —
plus a regression test that the `=` routine begins with the length guard while an
ordering `<` keeps the min computation.

## Completion requirements (O0298)

**Must:** given two owned string handles, when an optimized standalone DOS program
compares them for ordering, then compare the common prefix in complete words and
resolve a mismatching word by comparing its first and, if necessary, second byte.
If the common prefix agrees, order by unsigned descriptor lengths. Empty strings
must not cause a memory read. All six relational operators and ordering SELECT CASE
arms retain their existing observable results; both handles are consumed exactly once.

**Must:** given an equal-length comparison on an optimized 386-or-later target,
when at least four bytes remain, then use REPE CMPSD and compare the remaining
zero to three bytes without reading beyond either descriptor. On older targets
retain REPE CMPSW and the odd byte. Different lengths still bypass the scan.

**Must:** given optimization disabled, preserve the existing runtime bytes and call
targets. Emit the new ordering entry only for optimized runtimes, and keep the
legacy entry available for separately compiled units and mixed-mode linkage.

**Should:** exercise empty, prefix, equal, odd/even and dword-tail boundaries,
mismatch at either byte of a word, and unsigned byte ordering with executable
regressions and code-shape assertions. Compare optimized output to faithful output.

**Could:** profile representative programs on actual 8086/8088/386 hardware.
The estimated mismatch overhead makes widening a trade-off, not a universal speedup.

**Won't:** change the portable runtime ABI, string ownership or faithful code layout,
or claim measured timing without hardware measurements.

Reference: Intel 80386 Programmer's Reference Manual, [CMPS](https://pdos.csail.mit.edu/6.828/2018/readings/i386/CMPS.htm)
(instruction semantics only; no external implementation code).

## Ordering and 386 implementation

The optimized standalone DOS emitter binds the existing three-way ABI to
`rt_strcmpwide` in its own trimmable section. It computes the unsigned minimum
length, skips the scan for a zero minimum, and compares whole words with
`REPE CMPSW`. On mismatch, it rewinds SI and DI by two and compares the first
byte, then the second if needed. If all whole words agree, an odd final byte
is compared. The first differing unsigned byte determines ordering; only when
the complete common prefix agrees are the descriptor lengths compared.
All exits from the scan restore DS exactly once without destroying the byte
comparison flags. The shared epilogue frees both handles.

The equality entry uses `REPE CMPSD` when optimization is enabled and the target
permits 32-bit general-purpose instructions. It compares the remaining zero
to three bytes with `REPE CMPSB`. Only the operand size is widened; the
16-bit addresses and repeat counter are retained. Earlier CPUs use the original
word-and-byte scan. Unequal lengths and empty equal strings never read content.

Faithful runtime emission skips the new ordering section entirely and retains
the existing equality bytes. Separately linked units retain the legacy
three-way call target, and portable IR callers retain their existing ABI.
The ordering widening is not universally faster: the byte-wise mismatch
resolution was estimated to cost around 52 cycles on an 8086, with a
break-even around six common bytes; actual gains depend on CPU, alignment
and workload. This remains an estimate, not a measured result.

Regression coverage: `StringCompareWideningTests` exercises both optimizer
modes, unsigned ordering, empty and prefix comparisons, mismatches at either
byte of a word, odd tails, and the 386 dword/tail boundaries.
The executable label check distinguishes the new optimized entry from the
faithful runtime. `OptimizerTests` checks the equality length guard and
`StringCompareEqualityTests` checks IR ownership-preserving classification.
Full dialect-oracle and hardware profiling results are not established by these
focused tests.

## The idea

For `=` and `<>`, two strings of **different lengths** are unequal — no byte
needs to be examined. Testing lengths first turns the common negative case into
two loads and a compare, and the positive case can then run a widened content
comparison (`REPE CMPSW`/`CMPSD`) since the lengths are known equal.

Ordering comparisons (`<`, `>`) still need the content, but can compare the
common prefix wide and only then consider the length difference.

## Applies to

```basic
DIM a$, b$
IF a$ = b$ THEN ...
```

## What it needs

- The length guard in `StrCmp` itself — one implementation benefiting every
  program, rather than a codegen pattern.
- Widened content comparison with a tail
  ([O0241](O0241-dword-string-copy.md) does the same for copying).
- PB's exact comparison semantics for the ordering forms, including how a
  shorter string that is a prefix of a longer one orders.
