# O0286 — Allocation elimination

| | |
|---|---|
| **Status** | 🟡 Partial — scalar replacement of fresh string producer trees and complete local owner-use graphs implemented; interprocedural escape proofs and other heap object kinds remain open |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/StringAllocationElimination.cs`, `Ir/Passes/StringByteRead.cs`, `Ir/Passes/StringSliceView.cs` |
| **Tests** | `O0286AllocationEliminationTests`, `O0286PipelineTests`, `O0286ScalarObservationTests`, `SelfDifferentialTests`, `tests/diff/**/O0286.BAS` |
| **Related** | [O0260](O0260-escape-analysis.md), [O0059](O0059-scalar-replacement.md), [O0287](O0287-stack-promotion.md), [O0009](O0009-string-temp-economy.md) |

## The idea

A heap allocation whose contents can live entirely in registers or a frame slot
should not happen at all. For string-heavy BASIC this is the largest class of
avoidable work in the program: every intermediate string is a `StrMem`
allocation, a copy, and a `StrFree` — and a compaction risk.

## Applies to

```basic
DIM s$, n%
n% = LEN(LEFT$(s$, 3))       ' the substring is allocated, measured, and freed
```

The temporary exists only to have its length taken.

## Now

Complete local def-use analysis now handles fresh string producer trees and local owners
whose readers are all scalar. The older targeted rewrites also remain:

- **`LEN(LEFT$(s$, n))`** and **`LEN(RIGHT$(s$, n))`** are reduced in the IR to
  `MIN(MAX(n, 0), LEN(s$))`. The source length is read at the original substring
  call site so the consuming runtime-handle lifetime and observable call ordering
  remain unchanged.
- **`LEN(MID$(s$, start, n))`** and **`LEN(MID$(s$, start))`** likewise become scalar
  length arithmetic. The rewrite preserves the runtime's 1-based start semantics:
  starts below 1 clamp to 1, starts beyond the source return zero, non-positive
  explicit lengths return zero, and lengths past the remainder clamp to the end.
  Nested length-only slices are eliminated to a fixpoint.
- **`PRINT CHR$(n)`** prints the single byte (`n AND 255`) directly through the same
  `rt_print_str` the string-literal path uses, on a one-byte scratch cell — no
  1-char string is allocated and freed just to print it. This is the control-code
  idiom (`PRINT CHR$(13); CHR$(10)`, `CHR$(27)` escape sequences, `CHR$(7)` bell).
  Optimize-gated, so the faithful build keeps the `rt_chr` allocation and
  `rt_str_print`; verified by a DOSBox self-diff (printable and computed bytes,
  optimizer on and off) and an `absent-call rt_str_print` byte assertion.
- **`ASC(MID$(s$, i, 1))`** and its `LEFT$`/`RIGHT$`/two-argument siblings read the
  byte straight from the source buffer with no substring allocation — see
  [O0297](O0297-substring-view.md).

The length-only substring rewrite still requires exactly one user, `rt_str_len`.
The scalar producer-tree analysis below additionally accounts for every supported
reader of a local owner before removing its allocation and release.

## What it needs

- [O0260](O0260-escape-analysis.md) for shared interprocedural escape proofs.
  The local scalar use analysis below proves all supported consumers without a
  shared cross-procedure escape analysis; other heap object representations still
  need their own scalar-observation contracts.
- Further per-intrinsic rewrite rules, for example bounded comparisons such as
  `LEFT$(a,n) = LEFT$(b,n)` ([O0297](O0297-substring-view.md) generalizes this).
- Where the object is needed but not on the heap, the answer is
  [O0287](O0287-stack-promotion.md).

## Scalar observations of fresh allocation trees

**Must:** given a single-use fresh string expression whose result is observed only
by LEN, derive the result without allocating when its length can be proven
as a scalar expression. CHR$ has length one even for byte zero; SPACE$ and
numeric STRING$ have the count when the shared SSA range analysis proves it is
in 0..255. A validated literal has its specified byte length; case conversion
preserves length; concatenation (including the literal-append and multi-concat
forms) sums the lengths when the complete upper bound is at most 255. Empty
null-handle pieces have length zero. Negative or unbounded counts stay calls,
including any runtime error they may raise.
ASC(CHR$(n)) returns the unsigned low byte of n, including zero and high-bit
bytes. Two fresh CHR$ operands of a consuming comparison become unsigned byte
comparisons, producing exactly -1/0/1 for ordering or 0/1 for equality. A fresh proven tree immediately released without reading it can likewise
disappear. All argument computations remain in their original order.

**Must:** prove every use of a fresh owner. A single consuming LEN/ASC/free is
one proof; another is a local owner with exactly one final release, read only by
non-consuming LEN or by private copies whose sole consumers are LEN, ASC of a
proven CHR$, or free. Scalar values replace all these observations; no owner or
copy needs a heap slot. The original owner must outlive every copy and reader.
Alternatively, a conditional may consume the fresh owner once in each of two
exclusive single-entry arms. Both arms must have supported scalar consumers
before any heap observation, with no other users.
Reject an unknown producer or handle user (including a store, return, or unknown
call), inline assembly, error handlers, or intervening instructions that can
observe or change the heap. Producers must be in one block; readers and the
final release may be in that block or in an acyclic region where every path
reaches the same consumer, every graph call dominates it and no external entry
can bypass the producer. Reject side exits, external joins and cycles. Emit the scalar length at the root producer so it dominates every
reader. Only scalar casts, comparisons, selects, non-trapping integer arithmetic
and recognized graph calls may intervene. No target-specific
runtime entry, frame buffer or new allocation is introduced.

**Should:** run at the existing optimized module pass point and simplify nested
trees to a fixpoint; the faithful pipeline remains untouched.

**Could:** extend the producer proof with larger target-aware size bounds and
shared cross-procedure escape summaries. **Won't:** speculate about unknown calls, materialize
escaping objects, or remove allocations with observable heap effects. The usual
optimization assumption of sufficient string heap applies, as for the existing
substring rules.

Given a fresh CHR$, bounded fill, case-converted or concatenated expression,
when LEN alone consumes it, then only its scalar length remains. Given an ASC
of CHR$, when optimized, then the low byte remains. Given a sole immediate free,
when optimized, then no allocation or release remains. Given a second supported scalar reader and a final release, when optimized,
then both readers reuse scalar values. Given the same lifetime across a unique
unconditional edge, when optimized, then the scalar value dominates the later
consumer. Given a pure diamond where both arms reach the same consumer, when
optimized, then the allocation is eliminated. A side exit, cycle or external
entry prevents the rewrite. Given two fresh CHR$ operands, when compared,
then the unsigned bytes determine the exact scalar result. Given an IF whose
two arms each consume the same fresh owner once, when both arms are transparent
up to their consumers, then the owner disappears and both arms reuse scalars.
Given an escaping user or an intervening
observable operation, when optimized, then the tree stays.

Reference: [LLVM transform passes (SROA)](https://llvm.org/docs/Passes.html#sroa-scalar-replacement-of-aggregates)
for the general scalar-replacement principle. The implementation is original
and uses the existing runtime contracts in `DosRuntime.Strings.cs`,
`PortableRuntime.Strings.cs` and `runtime/pbc_rt.c`; no external code is reused.
