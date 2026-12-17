# O0330 — Library call recognition

| | |
|---|---|
| **Status** | ✅ Implemented for proven counted library idioms; unsupported shapes remain unchanged |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/LibraryCallRecognition.cs` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Verified by** | `LibraryAndMemoryIdiomTests`, `O0330LibraryRuntimeTests`, `O0330MemoryScanExecutionTests`, `O0330MemoryMoveExecutionTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0020](O0020-idiom-replacement.md), [O0073](O0073-algorithmic-idiom-catalog.md), [O0339](O0339-memory-routine-by-size.md) |

## The idea

Hand-written loops that reimplement a runtime primitive are replaced by the
primitive: `memcpy`, `memset`, `memcmp`, `strlen`, a search, a math routine. The
runtime version is written once, tuned once
([R0003](R0003-string-engine.md)), and widened per target
([O0241](O0241-dword-string-copy.md)) — which no open-coded loop will ever be.

## Legality

The replaced region must contain only the induction, control and data-flow
instructions that implement the primitive. For fill/copy the memory operation
must execute exactly once per iteration: it dominates the latch and is outside
the test header, and the remaining control-flow graph after removing the
backedge is acyclic. No side entrance, extra exit or observable operation may
disappear. The copy load must dominate the store. A declined match leaves the
IR, including its declarations, unchanged.

The exact-execution checks follow the legality boundary described by LLVM's
loop idiom recognition, with a narrower independent matcher. Resulting LLVM
memory intrinsics are available to
[O0339](O0339-memory-routine-by-size.md).

## Recognized idioms

Must: given a wrap-free constant counted loop with unit step in either direction, with a single
unconditional integer load/store pair (8, 16, 32 or 64 bits), or an invariant
integer fill whose bytes are all identical, recognize a contiguous range in
ordinary compiler-owned storage. The index may be an element-indexed GEP or a
byte offset equal to the counter multiplied by the element width. Constant
additive offsets before or after scaling are allowed only when each intermediate
integer operation and the final allocation range are proved wrap-free. Both endpoints
must fit their allocation and the byte count must fit the portable targets' signed 16-bit index
(and thus also the DOS runtime's unsigned word count). An empty loop, an out-of-range access, an extra
instruction (including a bounds check), a noncontiguous stride, or a possibly
overlapping copy without a direction proof must be left untouched. A wide fill with nonuniform bytes
must not become memset. A dynamic byte fill remains supported.

Given a bounded byte equality loop whose only side exit reports inequality
and whose normal exit reports equality, replace its result with a zero/nonzero
test of the existing `rt_mem_compare` routine. Require known ordinary storage,
a positive exact bound, no extra effects and no other loop live-outs. Do not
substitute a comparison of signed or floating values for raw byte equality.

Must: recognize direction-compatible copying between constant-offset ranges
of the same allocation. Overlap is permitted only when a forward traversal
moves bytes toward lower addresses or a backward traversal moves bytes toward
higher addresses. The directional `rt_memmove_forward` / `rt_memmove_backward`
entries have that explicit precondition: C reuses `memmove`, portable targets
copy in the proved direction, and DOS uses the existing forward kernel or a
backward `REP MOVSB` kernel that restores the direction flag. Disjoint ranges
may use memcpy in either direction. The opposite traversal may propagate
previously stored bytes and must remain a loop. Identical addresses remain
unchanged. No generic overlap contract is introduced for existing `rt_mem_copy`.

Must: recognize a bounded byte scan that exits at the first matching byte or
returns the end index on exhaustion. The result is the original induction
index (including its initial offset), not a one-based position or a pointer.
Zero as the needle is the bounded `strlen` (`strnlen`) case; any invariant byte
is a linear search (`memchr`) case. The runtime accepts a proven range and
returns the relative index or the supplied length. Require a limit within the
signed 16-bit index range used by all targets, no other observable instructions,
and no externally visible loop value other than the index. Empty scans remain
unchanged, as do missing bounds proofs, side entrances and extra exits. The DOS
kernel uses `REPNE SCASB`, C uses `memchr`, and portable targets share a byte loop.

Must: recognize a counted, side-effect-free integer power recurrence
`acc = acc * factor` where `factor` is invariant, the accumulator is only read
by its update within the loop, and its final value is the sole live-out.
For at least 16 iterations of an 8/16/32-bit wrapping integer recurrence,
call a shared generated `pb_o0330_mul_pow` routine using exponentiation by
squaring modulo 2^32, truncating to the original width. Integer congruence
makes this exact even after wraparound; floating multiplication, checked
arithmetic, additional observers, and shorter recurrences stay unchanged.
The helper is an ordinary target-independent IR function, not an external
dependency. See [binary modular exponentiation](https://courses.cs.washington.edu/courses/cse311/20sp/lectures/lecture15.html).

Should: recognize additional math idioms; retain the original loops whenever
their runtime contracts or proofs are unavailable. Could: extend the affine
address matcher to additional equivalent shapes. Won't: speculate about raw
pointers, remove bounds checks, or approximate floating results.

Reference: [LLVM Language Reference — memory intrinsics](https://llvm.org/docs/LangRef.html#standard-c-c-library-intrinsics)
and [C byte comparison semantics](https://en.cppreference.com/w/c/string/byte/memcmp).
The implementation is derived from these semantic contracts and the existing
repository IR/runtime; no external implementation code is reused.

## Observable behavior

Given a proved range and matching control flow, replacing the loop preserves
the bytes written and the live-out value, including the first matching index
or the exhausted scan bound. Given zero trips, an unproved range, an explicit
bounds/overflow check, a device read, an extra observer, or a traversal whose
overlap changes the source before it is read, the original loop remains.

The IR tests assert the selected calls and declined cases; the runtime tests
exercise the segmented calling convention and known-answer bytes. The dialect
differential test compares optimized and unoptimized output byte-for-byte
against an independently calculated result.

## Conservative limits

The matcher is not an unrestricted source-pattern rewriter. Lexicographic
ordering and other comparison result shapes, unbounded scans, general
length-prefixed BASIC string expressions (such as repeated `MID# O0330 — Library call recognition

| | |
|---|---|
| **Status** | ✅ Implemented for proven counted library idioms; unsupported shapes remain unchanged |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/LibraryCallRecognition.cs` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Verified by** | `LibraryAndMemoryIdiomTests`, `O0330LibraryRuntimeTests`, `O0330MemoryScanExecutionTests`, `O0330MemoryMoveExecutionTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0020](O0020-idiom-replacement.md), [O0073](O0073-algorithmic-idiom-catalog.md), [O0339](O0339-memory-routine-by-size.md) |

## The idea

Hand-written loops that reimplement a runtime primitive are replaced by the
primitive: `memcpy`, `memset`, `memcmp`, `strlen`, a search, a math routine. The
runtime version is written once, tuned once
([R0003](R0003-string-engine.md)), and widened per target
([O0241](O0241-dword-string-copy.md)) — which no open-coded loop will ever be.

## Legality

The replaced region must contain only the induction, control and data-flow
instructions that implement the primitive. For fill/copy the memory operation
must execute exactly once per iteration: it dominates the latch and is outside
the test header, and the remaining control-flow graph after removing the
backedge is acyclic. No side entrance, extra exit or observable operation may
disappear. The copy load must dominate the store. A declined match leaves the
IR, including its declarations, unchanged.

The exact-execution checks follow the legality boundary described by LLVM's
loop idiom recognition, with a narrower independent matcher. Resulting LLVM
memory intrinsics are available to
[O0339](O0339-memory-routine-by-size.md).

## Recognized idioms

Must: given a wrap-free constant counted loop with unit step in either direction, with a single
unconditional integer load/store pair (8, 16, 32 or 64 bits), or an invariant
integer fill whose bytes are all identical, recognize a contiguous range in
ordinary compiler-owned storage. The index may be an element-indexed GEP or a
byte offset equal to the counter multiplied by the element width. Constant
additive offsets before or after scaling are allowed only when each intermediate
integer operation and the final allocation range are proved wrap-free. Both endpoints
must fit their allocation and the byte count must fit the portable targets' signed 16-bit index
(and thus also the DOS runtime's unsigned word count). An empty loop, an out-of-range access, an extra
instruction (including a bounds check), a noncontiguous stride, or a possibly
overlapping copy without a direction proof must be left untouched. A wide fill with nonuniform bytes
must not become memset. A dynamic byte fill remains supported.

Given a bounded byte equality loop whose only side exit reports inequality
and whose normal exit reports equality, replace its result with a zero/nonzero
test of the existing `rt_mem_compare` routine. Require known ordinary storage,
a positive exact bound, no extra effects and no other loop live-outs. Do not
substitute a comparison of signed or floating values for raw byte equality.

Must: recognize direction-compatible copying between constant-offset ranges
of the same allocation. Overlap is permitted only when a forward traversal
moves bytes toward lower addresses or a backward traversal moves bytes toward
higher addresses. The directional `rt_memmove_forward` / `rt_memmove_backward`
entries have that explicit precondition: C reuses `memmove`, portable targets
copy in the proved direction, and DOS uses the existing forward kernel or a
backward `REP MOVSB` kernel that restores the direction flag. Disjoint ranges
may use memcpy in either direction. The opposite traversal may propagate
previously stored bytes and must remain a loop. Identical addresses remain
unchanged. No generic overlap contract is introduced for existing `rt_mem_copy`.

Must: recognize a bounded byte scan that exits at the first matching byte or
returns the end index on exhaustion. The result is the original induction
index (including its initial offset), not a one-based position or a pointer.
Zero as the needle is the bounded `strlen` (`strnlen`) case; any invariant byte
is a linear search (`memchr`) case. The runtime accepts a proven range and
returns the relative index or the supplied length. Require a limit within the
signed 16-bit index range used by all targets, no other observable instructions,
and no externally visible loop value other than the index. Empty scans remain
unchanged, as do missing bounds proofs, side entrances and extra exits. The DOS
kernel uses `REPNE SCASB`, C uses `memchr`, and portable targets share a byte loop.

Must: recognize a counted, side-effect-free integer power recurrence
`acc = acc * factor` where `factor` is invariant, the accumulator is only read
by its update within the loop, and its final value is the sole live-out.
For at least 16 iterations of an 8/16/32-bit wrapping integer recurrence,
call a shared generated `pb_o0330_mul_pow` routine using exponentiation by
squaring modulo 2^32, truncating to the original width. Integer congruence
makes this exact even after wraparound; floating multiplication, checked
arithmetic, additional observers, and shorter recurrences stay unchanged.
The helper is an ordinary target-independent IR function, not an external
dependency. See [binary modular exponentiation](https://courses.cs.washington.edu/courses/cse311/20sp/lectures/lecture15.html).

Should: recognize additional math idioms; retain the original loops whenever
their runtime contracts or proofs are unavailable. Could: extend the affine
address matcher to additional equivalent shapes. Won't: speculate about raw
pointers, remove bounds checks, or approximate floating results.

Reference: [LLVM Language Reference — memory intrinsics](https://llvm.org/docs/LangRef.html#standard-c-c-library-intrinsics)
and [C byte comparison semantics](https://en.cppreference.com/w/c/string/byte/memcmp).
The implementation is derived from these semantic contracts and the existing
repository IR/runtime; no external implementation code is reused.

 calls),
dynamic trip counts, noncontiguous strides, other math recurrences and
additional affine forms need separate legality proofs. In particular,
`$ERROR BOUNDS` behavior is preserved by refusing regions with bounds checks,
not by erasing those checks speculatively.
