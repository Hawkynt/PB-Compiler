# O0154 — SWAR search idioms

| | |
|---|---|
| **Status** | ✅ Implemented (bounded DOS runtime scans) |
| **Stage** | Runtime |
| **Source** | `Runtime/DosRuntime.SwarSearch.cs`, `DosRuntime.Strings.cs`, `DosRuntime.Extras.cs`, `DosRuntime.ArrayNum.cs` |
| **Gate** | `--optimize`; 8086 integer instructions only |
| **Verified by** | `PowerBasic.Compiler.Tests/CodeGen/SwarSearchTests.cs`, `tests/diff/O0154.BAS` |
| **Related** | [O0153](O0153-swar-arithmetic.md), [O0073](O0073-algorithmic-idiom-catalog.md), [R0003](R0003-string-engine.md) |

## Specification

Must: scan two adjacent bytes at a time in the DOS runtime for general INSTR
(candidate first bytes), literal-character INSTR, bounded ASCIIZ length and
LTRIM$ (two spaces at once). For equality ARRAY SCAN over BYTE elements,
use the same bounded byte search. Preserve the scalar runtime when optimization
is disabled. No additional ISA feature, allocation or calling convention change.
The literal-character INSTR (`rt_scanchar`) and the one-byte needle of general
INSTR share [O0252](O0252-safe-overread-versioning.md)'s versioned word scan,
which also compares two bytes per load and adds the proven heap-top padding lane.

Must: return the first match in address order, with the original 1-based INSTR
and ARRAY SCAN positions and zero on absence; ASCIIZ returns the number of
bytes before the first NUL, capped at its capacity. Never load a word unless
two bytes remain in the scan range and its offset is not FFFFh. Preserve the
existing handling of empty inputs, starting offsets and string ownership.
For a substring, verify candidates with the original full comparison.

Should: reuse the same word predicate at all search sites. Could: widen further
on 386+ if measurements justify it. Won't: infer arbitrary user-written array
loops, change other numeric ARRAY SCAN predicates, or change non-DOS backends.

## Algorithm

For a 16-bit word XORed with a broadcast needle byte, the expression
`(v - 0101h) AND NOT v AND 8080h` is nonzero iff at least one byte is zero.
For an ASCIIZ search the broadcast is zero. This is an existence predicate,
not an exact lane mask: a borrow from a zero low byte can flag a high byte
equal to one. Resolve a possible hit in address order with byte comparisons,
and use the scalar path for the last byte. For LTRIM$, equality to 2020h
proves both bytes are spaces without a borrow-sensitive predicate.

Reference: Sean Eron Anderson, [Bit Twiddling Hacks — zero byte and byte value
detection](https://graphics.stanford.edu/~seander/bithacks.html#ZeroInWord)
(public-domain individual snippets). The emitted 8086 instruction sequence is
derived from the mathematical predicate, not copied from an external runtime.

## Observable behavior

- Given a string with a hit in either lane, both lanes, or an odd tail, when
  searched, then the earliest eligible 1-based index is returned.
- Given a missing byte, empty string, out-of-range start, or a substring whose
  first-byte match is a false candidate, then the original result is preserved.
- Given embedded NUL or high-bit bytes, when searched as dynamic string data,
  then those are ordinary bytes. Given a bounded ASCIIZ buffer, NUL ends the scan.
- Given leading spaces in an empty, odd, or even-length string, when trimmed,
  then only the leading ASCII spaces disappear.
- Given a BYTE array and an equality scan, then the first relative match is
  returned, including the last odd element; all other numeric scans stay scalar.
- Given either optimizer mode, then output is identical; only the optimized
  DOS image contains the SWAR predicate.
