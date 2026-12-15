# O0303 — Formatted-print specialization

| | |
|---|---|
| **Status** | 🟡 Partial (constant IR fields become pooled literal output; dynamic fields still use `rt_usefmt`) |
| **Stage** | Emitter |
| **IR** | `PowerBasic.Compiler/Ir/Passes/FormattedPrintSpecialization.cs` |
| **Related** | [P0007](P0007-trivial-io-lowering.md), [P0001](P0001-runtime-trimming.md), [R0003](R0003-string-engine.md) |

## The idea

`PRINT USING` and `PRINT` with mixed operands go through formatting helpers.
When the format is a **literal**, interpreting its field structure is compile-time
work: emit a straight-line sequence of the specific conversions the format calls
for, and avoid the general formatter wherever the value is known too.

The planned [P0007](P0007-trivial-io-lowering.md) is the extreme case — a program
whose whole output is known. O0303 works at a smaller granularity, so a constant
formatted field can disappear even when the surrounding statement or program still
contains dynamic output.

## Applies to

```basic
DIM n%, s$
PRINT USING "###.##"; x!
PRINT "n="; n%; " s="; s$
```

## IR implementation

Literal `PRINT USING` formats are already parsed by `Runtime.UsingFormat` during
IR lowering. Each numeric field reaches the IR as a scaled, ties-to-even rounded
`i32` plus the packed width/decimal/grouping specification consumed by
`rt_usefmt`; literal runs are already ordinary `rt_print_str` calls.

`FormattedPrintSpecialization` runs in the existing late `strfold` module phase,
after SCCP and the other function value passes have exposed constants. When both
the scaled field value and packed specification are constant, it renders the DOS
runtime's current fixed-point contract at compile time and replaces
`rt_using_field` with a pooled `rt_print_str` literal. The file form preserves its
file-number operand and becomes `rt_fprint_str`, so file selection remains where
the original call performed it. LPRINT and USING$ continue to work through the
same ordinary print routing/capture mechanism.

The renderer deliberately mirrors the runtime surface rather than genuine PB
features the runtime does not implement: right alignment, sign inside the field,
optional thousands grouping, decimal zero-fill, and non-truncating field overflow.
The value has already been rounded and decimal-scaled before this pass sees it.

## Dynamic field specialization

- Must: given a dynamic scaled value and a compile-time packed specification within
  the existing portable formatter's buffer limits (width at most 64, decimals at
  most 23), replace the generic call with a private IR conversion specialized to
  the field. The specification is not a runtime argument. Share one conversion
  per distinct specification and destination.
- Must: preserve the entire signed 32-bit domain, including the minimum value,
  leading fractional zeroes, grouping, sign, padding and non-truncating overflow.
  The original scale and rounding instructions remain untouched.
- Must: emit the resulting byte run through the existing raw print ABI, preserving
  the file number, printer selection, capture and column accounting. Reuse the
  compiler-owned DS print staging buffer; no BASIC string allocation is needed.
- Must: leave unknown specifications, out-of-contract oversized fields, and
  functions with opaque assembly or error handlers on the existing path.
- Should: allow runtime trimming to remove the generic formatter when no remaining
  caller needs it; omit grouping and decimal-point work when the field does not
  request it.
- Could: further tune digit conversion for individual machine targets.
- Won't: extend the language's formatting syntax or change unoptimized output.

Given a literal format and a runtime value, when optimization is enabled, the
generated IR must contain a defined field converter with no packed-format argument
or call to the general formatter. Given the same source with optimization disabled,
the existing generic call remains the oracle. Given an unknown format, no
specialization may be inferred.

The repository's existing runtime is the compatibility contract. The
[QuickBASIC language reference](https://pcjs.jdmulloy.com/documents/books/mspl13/basic/qblang/)
describes the broader historical syntax; it is not a reason to introduce features
that the current runtime does not support. No external implementation code is used.

## Validation contract

The middle-end regression tests pin the formatter-sensitive cases independently:
fractional alignment, negative values, thousands grouping, leading fractional
zeroes, values wider than their fields, the full signed-32-bit magnitude, file
routing, dynamic specialization, helper reuse, and the unknown-specification fallback. The existing backend `PRINT USING` oracle tests
continue to cover routed-vs-direct output including x87 ties-to-even rounding,
printer output and USING$ capture.
