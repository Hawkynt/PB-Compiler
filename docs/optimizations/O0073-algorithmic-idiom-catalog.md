# O0073 — Wider algorithmic idiom catalog

| | |
|---|---|
| **Status** | 🟡 Partial — conservative recognizers for all five families; broader shapes and oracle verification outstanding |
| **Stage** | Emitter (extends [O0020](O0020-idiom-replacement.md)) |
| **Source** | `Ir/Passes/RecurrenceClosedForm.Geometric.cs`, `IfConversion.ExtremaScans.cs`, `BubbleSortRecognition.cs`, `StaticSearchRecognition.Runtime.cs`, `StringCapacityHoisting.CharacterFill.cs`, `IrMiddleEndPipeline.cs` |
| **Tests** | `WiderAlgorithmicIdiomTests`, `ExtremaScanTests`, `BubbleSortIdiomTests`, `StaticDispatchOptimizationTests`, `CharacterFillIdiomTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0020](O0020-idiom-replacement.md), [O0026](O0026-auto-vectorization.md), [O0030](O0030-induction-variable-strength-reduction.md) |

## The idea

[O0020](O0020-idiom-replacement.md) recognizes four whole-loop shapes (empty
body, constant fill, arithmetic series, array copy). The catalog can grow, and
each addition replaces a loop with something the runtime already does better:

| Idiom | Replacement |
|---|---|
| MIN/MAX scan `IF a(i) > m THEN m = a(i)` | a tight scan with the element pointer and accumulator resident, no reload |
| bubble/insertion sort shapes | `ARRAY SORT` (already a verified runtime primitive) |
| linear search `IF a(i) = k THEN found = i : EXIT FOR` | `ARRAY SCAN` |
| `s$ = s$ + CHR$(x)` build loops | a single pre-sized buffer fill |
| geometric series / power accumulation | closed form where exact |

## Applies to

```basic
$OPTIMIZE SPEED
DIM a%(0 TO 999), i%, j%, t%
FOR i% = 0 TO 998
  FOR j% = 0 TO 998 - i%
    IF a%(j%) > a%(j%+1) THEN t% = a%(j%) : a%(j%) = a%(j%+1) : a%(j%+1) = t%
  NEXT
NEXT
```

## Implemented shapes

The SPEED pipeline recognizes wrapping affine integer recurrences, empty-branch
integer extrema reductions, complete static word-array bubble and adjacent-swap
insertion sorts, first-match static word-array searches, and invariant CHR$
recurrences starting from an empty string. Numeric sorts and searches use the
existing ARRAY SORT/SCAN runtime parameter block. Constant-table dispatch also
preserves the first index of duplicate keys. Noncanonical or unproved shapes
are retained. The examples describe accepted semantic shapes; source lowering
must still expose those shapes to the recognizers.

## Equivalent BASIC

```basic
ARRAY SORT a%(0)
```

## What it needs

- A pattern language for whole-loop recognition that is precise enough to be
  safe: every recognizer must prove the replacement is **bit-identical**,
  including for pathological inputs (equal elements, wrap-around indices,
  zero-trip loops).
- The `$OPTIMIZE SPEED` gate and the delay-loop caution from
  [O0020](O0020-idiom-replacement.md) apply unchanged.
- Sorting is the sharpest case: `ARRAY SORT`'s ordering must match the
  hand-written comparison exactly, including for unsigned element types where
  the runtime widens through the x87.

## Requirements and acceptance

- **Must:** preserve values, side effects, errors, loop exit state and the SPEED gate.
- **Must:** recognize exact integer power accumulation and affine geometric accumulation
  (`t = t * k + b`, including `b = 0`) with known positive trip count. The update
  must be unconditional, pure, and private to the recurrence; one iteration
  must be acyclic after removing the counted back edge, and no address-taken
  block may be bypassed. No intermediate
  value may escape. The replacement is the affine map raised to the trip count
  by composition modulo the integer width, not division by `k - 1`.
- **Must:** decline checked arithmetic, floating point, early exits, nonconstant
  coefficients, hidden control flow and ambiguous exit values.
- **Must:** recognize the conservative scan, sort, search and string-fill shapes
  specified below only where their observable state can be preserved.
- **Could:** generalize to other element widths and equivalent loop shapes,
  including shift-and-insert sorting and loop-varying character fills.
- **Won't:** substitute an array primitive solely on syntactic similarity.

### Observable scenarios

Given a finite counted loop with a private wrapping INTEGER or LONG accumulator,
when its only update multiplies by a constant or multiplies and adds a constant,
then its final value equals repeated evaluation, including negative factors,
zero, unity and overflow. Given a reader of an intermediate value, an early exit,
or a potentially trapping update, when optimization runs, then the original
recurrence remains. Given optimization disabled or SIZE, then the existing
pipeline gate leaves the recurrence alone.

The affine composition is derived independently from modular integer arithmetic.
For background on the loop/reduction analysis model, see
[LLVM loop terminology](https://llvm.org/docs/LoopTerminology.html) and
[LLVM reductions](https://llvm.org/docs/Vectorizers.html); no external code is reused.

### Integer extrema and first-match search

Given a signed or unsigned 16-bit loop-carried accumulator and an already
evaluated candidate, when an ordering comparison selects exactly one of those
two values across an empty conditional arm, then form a select at the compare.
The existing flag-select lowering and register allocator can keep the reduction
in registers; no candidate load is moved or speculated. The loop's initial
value, trip count and counter remain unchanged. Reject nonempty arms, side
entries, extra merge phis, mismatched operands and hidden control flow.

Given a read-only constant table with repeated values, when a canonical
first-match linear search is replaced by static dispatch, then every distinct
key maps to its earliest visited index and failure retains its original
value. Later copies are dropped before the [O0334](O0334-binary-search-recognition.md)/[O0335](O0335-perfect-hash-data.md)
form is chosen, so a tree, verified data hash or switch only ever sees unique
keys; the hash still requires the kept indices to be the identity. Fixed-record
and string-view searches keep rejecting duplicates.

Reference: [LLVM reduction documentation](https://llvm.org/docs/Vectorizers.html).
The CFG and dispatch transformations are independent implementations.

Given a canonical zero-based first-match equality scan over a complete ordinary
static word array (including mutable storage), with a loop-invariant same-width
key and no other loop effects, when the optimizer recognizes it, then use the
existing numeric ARRAY SCAN parameter block and runtime entry. Convert its
one-based hit to the original zero-based index and keep the original failure
edge/value. For unsigned words, zero-extend the match into the full dword
staging width so the DOS x87 cannot read stale bytes from an earlier scan.
Accept a direct hit edge to the result phi or an equivalent chain
of branch-only forwarding blocks; every such block must be inside the proved
region. Decline dynamic/far storage, partial ranges, other observable loop
state, address-taken blocks, and unchecked noncanonical control flow. The
runtime entry yields only the index: an O0335 payload result or a preserved
hit region stays proven for constant tables only, so such a scan over mutable
storage keeps its loop. Constant tables with at least four distinct keys keep
the O0334/O0335 static forms.

### Bubble and adjacent-swap insertion sort

Given an ordinary static signed or unsigned word array of N elements, with
nested zero-based unit-stride loops `i = 0 .. N-2` and
`j = 0 .. N-2-i`, when the inner body compares adjacent elements and
conditionally swaps precisely those two, then lower to the numeric ARRAY SORT
runtime in the matching direction. Both counters and all swap temporaries
must be unobserved after the loops. Every instruction in the region must
belong to the proven shape; checked arithmetic, side entrances, unrelated
effects, escaping values, and mismatched element signedness decline.
An inverted comparison/branch and repeated loads in the swap arm are accepted
only when symbolic evaluation of the two addressed elements proves that the
original left and right values are exchanged. Reading an overwritten element
instead of the original value is not a swap. Address-taken blocks may not be
removed. Branch-only forwarding blocks from structured IF lowering may be
traversed, but the complete region must still match the proof.

The proof is the ordinary bubble-sort invariant: after each full pass, the
largest (or smallest for descending order) remaining element occupies its
final position. The runtime insertion sort gives the same sorted sequence of
raw integer words. Equal elements have identical bits; no TAGARRAY or other
observable identity is being reordered. Existing ARRAY SORT supplies the
implementation; no external sort code is imported.

The insertion variant starts the outer counter at 1 and walks the inner
counter from that position down to 1, comparing and swapping `a(j-1), a(j)`.
The inner loop may stop on the first ordered pair or finish walking the
sorted prefix. The same complete-storage, signedness and dead-counter proofs
are required. The shift-and-insert variant is outside this exact matcher.

### Character fill

Given a counted straight-line string recurrence beginning with the null/empty
handle, appending `CHR$(x)` with a loop-invariant integer code, when the
accumulator has no other in-loop reader and no other work can trap or observe
it, then construct the final string once using the existing `STRING$` runtime.
Both DOS entries fill the low byte of the same integer code; the count must
fit the positive signed word accepted by the DOS runtime. Keep the loop's
counter and all externally observable non-string state as before. Decline
nonempty initial values, variant codes, ambiguous ownership, source-empty
delays, hidden control flow and all other effects. As with O0353, allocation
pressure changes; equivalence under resource exhaustion is not established.

## Validation

The recognizer fixtures assert successful rewrites and conservative declines.
The dialect differential fixture compiles and executes a portable BASIC idiom
program with SPEED optimization and without optimization in every dialect.
This compares the compiler against its own plain build. The shared
`tests/diff/O0073.BAS` program also participates in each vintage dialect
battery: the original compiler/interpreter runs once, and pbc runs with
`--no-optimize` and `--optimize -OZF` against that same RESULT.TXT. For
interpreter oracles the last statement is SYSTEM rather than END. The test
covers negative values, duplicates, first/missing matches, extrema, a wrapping-
free affine recurrence and a repeated character. A missing oracle is a skip,
not evidence of equivalence; resource-exhaustion equivalence remains unproved.
