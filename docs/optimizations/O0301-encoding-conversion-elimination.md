# O0301 — Encoding-conversion elimination

| | |
|---|---|
| **Status** | ✅ Implemented — proven private conversion pairs; potentially lossy or observable conversions retained |
| **Source** | `Ir/Passes/StringConstantFold.cs` (`strfold`) |
| **Gate** | `--optimize` |
| **Verified by** | `EncodingConversionEliminationTests`; oracle batteries `ENCROUND.BAS` and `O0301.BAS` |
| **Stage** | Mid-end |
| **Related** | [O0286](O0286-allocation-elimination.md), [O0089](O0089-extension-elimination.md), [O0303](O0303-formatted-print-specialization.md) |

## The idea

Back-to-back conversions that cancel out should not happen, and a value should be
kept in the **representation its consumers want**. In PB the "encodings" are the
string/number boundary and the fixed/dynamic/ASCIIZ string forms:

| Pattern | Result |
|---|---|
| `VAL(STR$(integer))` | direct integer-to-`VAL` numeric conversion — **implemented for an adjacent/private pair** |
| `VAL(STR$(float))` | unchanged: formatted precision can discard information |
| `STR$(VAL(s$))` | unchanged: `STR$` normalizes spelling and precision |
| ASCIIZ → dynamic → same ASCIIZ | adjacent private load/store with identical storage and positive equal capacity: scan and write only the required NUL |
| ASCIIZ → dynamic → LEN | scan the original buffer at the original load point; no handle |
| `CHR$(ASC(s$))` | non-empty private literal: first byte, including NUL and high-bit bytes |
| `ASC(CHR$(n))` | private character handle: `n AND 255` |

## Applies to

```basic
DIM n&
n& = 123456
PRINT VAL(STR$(n&))          ' the temporary text representation is unobservable
```

A round trip through a named string variable is a wider data-flow problem: the store
makes the string representation observable until use/escape analysis proves otherwise.
This first slice therefore requires the formatter result to feed `VAL` directly.

The implemented IR form is:

```text
%text = call ptr @rt_str_from_i32(i32 %n)
%value = call f64 @rt_str_val(ptr %text)
```

and becomes:

```text
%value = sitofp i32 %n to f64
```

with the existing widening/narrowing after `VAL` left in place. Unsigned formatter
entries use `uitofp`; signedness is part of the proof, not inferred from the bits.
The same rule covers the 8-, 16-, 32- and 64-bit integer formatter entries.

## Implementation

`Ir/Passes/StringConstantFold.cs` performs the rewrite beside the other runtime-string
semantic folds. This is deliberately a module string pass rather than a generic cast
fold: to a value optimizer the formatter and parser are arbitrary calls, while the
string pass already knows the ownership contract of PB runtime handles.

The rewrite requires the formatter result to have **exactly one user**, the matching
`rt_str_val` call. Both calls consume/produce an owned temporary string handle; when
the pair is removed that handle is never allocated, parsed or freed. A second reader
therefore blocks the rewrite rather than being handed a handle whose producer vanished.

The formatter name and operand type must agree exactly (`i32` with
`rt_str_from_i32`, `u32` with `rt_str_from_u32`, and likewise for the other widths).
This prevents top-bit-set unsigned values from being silently reinterpreted as signed.

## Requirements and acceptance

- **Must:** preserve byte values, signedness, NUL termination, ownership and the point at which mutable storage is read.
- **Must:** retain conversions if any intermediate handle has another reader or the runtime contract cannot prove equivalence.
- **Should:** keep numeric results scalar and avoid copying ASCIIZ storage back onto itself.
- **Could:** extend the proof to distinct buffers and non-literal non-empty strings in a separate change.
- **Won't:** treat floating-point text formatting, empty ASC or arbitrary string stores as identities.

Given a private CHR$ result, when ASC consumes it, then only its low eight bits
remain, including for a zero or high-bit byte. Given a non-empty private literal
consumed by ASC and then CHR$, when folded, then the result is the first literal
byte; an empty or unknown literal must retain the calls. The private i32 → i16 → i32
signed conversion bridge used by BASIC's INTEGER result and CHR

Given an ASCIIZ load with a sole LEN consumer, when folded, then the bounded scan
occurs at the original load, before any intervening mutation. Given an adjacent
private load/store of the exact same pointer with equal constant capacity in
1..32767, when folded, then the unchanged prefix is not copied and a NUL is
written at min(length, capacity - 1). Even an unterminated full buffer receives
its final NUL. The tail after an existing terminator is left unchanged. Distinct
pointers, unequal capacities, intervening instructions and shared handles must
retain the store pair.

The shared `ENCROUND.BAS` battery runs against every available vintage dialect
oracle, using both the native default and opposite optimizer modes; `O0301.BAS`
additionally covers ASCIIZ on PB35/PB36. Dialects without a configured runnable
oracle remain unverified externally; the NUnit executed comparisons enumerate all
advertised dialects independently of the proprietary toolchains.

## Why the other directions stay unfused

- **Floating STR$ → VAL** is not an identity. PB chooses the printable precision from
  the declared type/dialect; text can therefore lose bits before `VAL` reparses it.
- **VAL → STR$** is visibly not an identity: whitespace, exponent spelling and
  significant digits may be normalized.
- **General ASCIIZ load → dynamic handle → ASCIIZ store** can truncate, write NUL
  and observe different storage. Only the exact same-storage case described above
  eliminates the copy, not the terminating write.
- **Generic CHR$(ASC(s$))** still needs a non-empty proof. DOS and portable runtimes
  disagree on empty ASC, and a multi-byte string is not its first character.

## References consulted

- PowerBASIC documentation for `STR$`/`VAL`: the functions are complementary for
  numeric text, while `STR$` defines a formatted representation rather than preserving
  the original source spelling. The implementation uses that behavioral contract only;
  no PowerBASIC source code is available or copied.
- LLVM InstCombine documentation/contributor guidance: redundant, target-independent
  representation conversions belong in canonical middle-end simplification when the
  transformation is proven semantics-preserving. LLVM documentation is Apache-2.0 WITH
  LLVM-exception; no LLVM implementation code was copied or translated.

This implementation is original and derived from PB runtime behavior plus the IR's
existing ownership/type contracts; it introduces no dependency and copies no external
implementation code.

The character and ASCIIZ rules are derived from the existing runtime ABI and implementations in
`DosRuntime.Strings.cs`, `DosRuntime.Extras.cs` and `PortableRuntime.Text.cs`, not external code.
Canonicalization guidance: https://llvm.org/docs/InstCombineContributorGuide.html.
s ABI is lossless
for that byte and is removed with the calls.

Given an ASCIIZ load with a sole LEN consumer, when folded, then the bounded scan
occurs at the original load, before any intervening mutation. Given an adjacent
private load/store of the exact same pointer with equal constant capacity in
1..32767, when folded, then the unchanged prefix is not copied and a NUL is
written at min(length, capacity - 1). Even an unterminated full buffer receives
its final NUL. The tail after an existing terminator is left unchanged. Distinct
pointers, unequal capacities, intervening instructions and shared handles must
retain the store pair.

## Why the other directions stay unfused

- **Floating STR$ → VAL** is not an identity. PB chooses the printable precision from
  the declared type/dialect; text can therefore lose bits before `VAL` reparses it.
- **VAL → STR$** is visibly not an identity: whitespace, exponent spelling and
  significant digits may be normalized.
- **General ASCIIZ load → dynamic handle → ASCIIZ store** can truncate, write NUL
  and observe different storage. Only the exact same-storage case described above
  eliminates the copy, not the terminating write.
- **Generic CHR$(ASC(s$))** still needs a non-empty proof. DOS and portable runtimes
  disagree on empty ASC, and a multi-byte string is not its first character.

## References consulted

- PowerBASIC documentation for `STR$`/`VAL`: the functions are complementary for
  numeric text, while `STR$` defines a formatted representation rather than preserving
  the original source spelling. The implementation uses that behavioral contract only;
  no PowerBASIC source code is available or copied.
- LLVM InstCombine documentation/contributor guidance: redundant, target-independent
  representation conversions belong in canonical middle-end simplification when the
  transformation is proven semantics-preserving. LLVM documentation is Apache-2.0 WITH
  LLVM-exception; no LLVM implementation code was copied or translated.

This implementation is original and derived from PB runtime behavior plus the IR's
existing ownership/type contracts; it introduces no dependency and copies no external
implementation code.

The character and ASCIIZ rules are derived from the existing runtime ABI and implementations in
`DosRuntime.Strings.cs`, `DosRuntime.Extras.cs` and `PortableRuntime.Text.cs`, not external code.
Canonicalization guidance: https://llvm.org/docs/InstCombineContributorGuide.html.
