# O0266 — Zero-length string intrinsic folding

| | |
|---|---|
| **Status** | ✅ Done — zero-count intrinsics and proven past-end two-argument MID$ fold |
| **Stage** | IR middle end |
| **Verified by** | `OptimizerTests.Emit_GivenZeroLengthLeftDollar_WhenPb36_ThenFoldedToEmptyNoCall`; `FlatTargetRuntimeTests` (`empty-string-identities`); `ZeroLengthStringIntrinsicTests` |
| **Source** | `Ir/Passes/StringConstantFold.cs` — `FoldEmptySubstring`, `FoldPastEndSubstring`, `KnownLengthUpperBound` |
| **Related** | [O0178](O0178-empty-string-simplification.md), [O0001](O0001-constant-folding.md), [O0016](O0016-value-fact-analysis.md), [O0180](O0180-string-length-caching.md), [O0181](O0181-empty-string-comparison.md) |
| **Split from** | [O0178](O0178-empty-string-simplification.md) |

## The idea

String intrinsics with a provably zero length produce the empty string:

| Expression | Result |
|---|---|
| `LEFT$(s$, 0)`, `RIGHT$(s$, 0)`, `MID$(s$, i, 0)` | `""` |
| `SPACE$(0)`, `STRING$(0, c)` | `""` |
| `MID$(s$, i)` where `i > LEN(s$)` is provable | `""` |

The two-argument MID$ uses the 1-based position and the remaining suffix.
The [QuickBASIC language reference](https://pcjs.jdmulloy.com/documents/books/mspl13/basic/qblang/)
describes an empty result past the end. The repository's DOS and portable runtimes
are the behavioral reference for the compiler's dialects; no external implementation
code is required.

## Requirements

- **Must:** Given a two-argument MID$ with a proven source byte-length upper
  bound and a signed start whose entire range is strictly above that bound,
  when the optimizing IR pipeline runs, then replace the result with handle
  zero and eliminate the substring call.
- **Must:** Given a start at or before the final byte, an unknown length or
  overlapping start range, then leave the two-argument intrinsic intact.
  An index outside the signed 16-bit count ABI is not a valid proof.
- **Must:** Preserve operand evaluation, traps and ownership. Only a private
  owned source handle (or null) may be consumed by the replacement.
  Eliminate a private literal producer, cancel a private duplication or release
  the owned source in place, as appropriate. Never remove an opaque producer
  or a start expression merely because its result is no longer needed.
- **Must:** Keep existing explicit-zero folds and the non-optimizing pipeline
  unchanged. Optimized and unoptimized output must agree in all dialects.
- **Should:** Recognize literal byte lengths, null handles and bounds from
  `SPACE# O0266 — Zero-length string intrinsic folding

| | |
|---|---|
| **Status** | ✅ Done — zero-count intrinsics and proven past-end two-argument MID$ fold |
| **Stage** | IR middle end |
| **Verified by** | `OptimizerTests.Emit_GivenZeroLengthLeftDollar_WhenPb36_ThenFoldedToEmptyNoCall`; `FlatTargetRuntimeTests` (`empty-string-identities`); `ZeroLengthStringIntrinsicTests` |
| **Source** | `Ir/Passes/StringConstantFold.cs` — `FoldEmptySubstring`, `FoldPastEndSubstring`, `KnownLengthUpperBound` |
| **Related** | [O0178](O0178-empty-string-simplification.md), [O0001](O0001-constant-folding.md), [O0016](O0016-value-fact-analysis.md), [O0180](O0180-string-length-caching.md), [O0181](O0181-empty-string-comparison.md) |
| **Split from** | [O0178](O0178-empty-string-simplification.md) |

## The idea

String intrinsics with a provably zero length produce the empty string:

| Expression | Result |
|---|---|
| `LEFT$(s$, 0)`, `RIGHT$(s$, 0)`, `MID$(s$, i, 0)` | `""` |
| `SPACE$(0)`, `STRING$(0, c)` | `""` |
| `MID$(s$, i)` where `i > LEN(s$)` is provable | `""` |

The two-argument MID$ uses the 1-based position and the remaining suffix.
The [QuickBASIC language reference](https://pcjs.jdmulloy.com/documents/books/mspl13/basic/qblang/)
describes an empty result past the end. The repository's DOS and portable runtimes
are the behavioral reference for the compiler's dialects; no external implementation
code is required.

## Requirements

- **Must:** Given a two-argument MID$ with a proven source byte-length upper
  bound and a signed start whose entire range is strictly above that bound,
  when the optimizing IR pipeline runs, then replace the result with handle
  zero and eliminate the substring call.
- **Must:** Given a start at or before the final byte, an unknown length or
  overlapping start range, then leave the two-argument intrinsic intact.
  An index outside the signed 16-bit count ABI is not a valid proof.
- **Must:** Preserve operand evaluation, traps and ownership. Only a private
  owned source handle (or null) may be consumed by the replacement.
  Eliminate a private literal producer, cancel a private duplication or release
  the owned source in place, as appropriate. Never remove an opaque producer
  or a start expression merely because its result is no longer needed.
- **Must:** Keep existing explicit-zero folds and the non-optimizing pipeline
  unchanged. Optimized and unoptimized output must agree in all dialects.
- **Should:** Recognize literal byte lengths, null handles and bounds from
  /`STRING# O0266 — Zero-length string intrinsic folding

| | |
|---|---|
| **Status** | ✅ Done — zero-count intrinsics and proven past-end two-argument MID$ fold |
| **Stage** | IR middle end |
| **Verified by** | `OptimizerTests.Emit_GivenZeroLengthLeftDollar_WhenPb36_ThenFoldedToEmptyNoCall`; `FlatTargetRuntimeTests` (`empty-string-identities`); `ZeroLengthStringIntrinsicTests` |
| **Source** | `Ir/Passes/StringConstantFold.cs` — `FoldEmptySubstring`, `FoldPastEndSubstring`, `KnownLengthUpperBound` |
| **Related** | [O0178](O0178-empty-string-simplification.md), [O0001](O0001-constant-folding.md), [O0016](O0016-value-fact-analysis.md), [O0180](O0180-string-length-caching.md), [O0181](O0181-empty-string-comparison.md) |
| **Split from** | [O0178](O0178-empty-string-simplification.md) |

## The idea

String intrinsics with a provably zero length produce the empty string:

| Expression | Result |
|---|---|
| `LEFT$(s$, 0)`, `RIGHT$(s$, 0)`, `MID$(s$, i, 0)` | `""` |
| `SPACE$(0)`, `STRING$(0, c)` | `""` |
| `MID$(s$, i)` where `i > LEN(s$)` is provable | `""` |

The two-argument MID$ uses the 1-based position and the remaining suffix.
The [QuickBASIC language reference](https://pcjs.jdmulloy.com/documents/books/mspl13/basic/qblang/)
describes an empty result past the end. The repository's DOS and portable runtimes
are the behavioral reference for the compiler's dialects; no external implementation
code is required.

## Requirements

- **Must:** Given a two-argument MID$ with a proven source byte-length upper
  bound and a signed start whose entire range is strictly above that bound,
  when the optimizing IR pipeline runs, then replace the result with handle
  zero and eliminate the substring call.
- **Must:** Given a start at or before the final byte, an unknown length or
  overlapping start range, then leave the two-argument intrinsic intact.
  An index outside the signed 16-bit count ABI is not a valid proof.
- **Must:** Preserve operand evaluation, traps and ownership. Only a private
  owned source handle (or null) may be consumed by the replacement.
  Eliminate a private literal producer, cancel a private duplication or release
  the owned source in place, as appropriate. Never remove an opaque producer
  or a start expression merely because its result is no longer needed.
- **Must:** Keep existing explicit-zero folds and the non-optimizing pipeline
  unchanged. Optimized and unoptimized output must agree in all dialects.
- **Should:** Recognize literal byte lengths, null handles and bounds from
   with a known nonnegative word count, and private copies of such proven handles; use the existing SSA interval analysis
  for nonconstant starts, including dominating guards.
- **Could:** Extend the set of length proofs as additional string facts become
  available.
- **Won't:** Speculate about mutable storage, introduce a new string lattice,
  or change any runtime ABI or dialect's substring semantics.

## Example

```basic
DIM t$
t$ = MID$("abc", 4)          ' empty; no rt_str_mid2 call
t$ = MID$("abc", 3)          ' "c"; not an empty-substring fold
```

The pass runs as `strfold` in the optimizing IR middle end. PB strings are
runtime handles, not ordinary SSA scalars. The existing constant folders alone
cannot infer the meaning of a consuming runtime call; the replacement must
account for its input handle even when the result is null.

The length proof is deliberately limited to null, matching literal byte counts,
constant nonnegative fill counts and duplicates of known handles whose owners
have only non-mutating uses. No arbitrary loaded handle or unknown producer
is assumed to have a length bound. The start interval is checked at the call's
block, not at its definition, so a dominating guard can prove the fold.
