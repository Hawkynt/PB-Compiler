# O0336 — Finite-state-machine compilation

| | |
|---|---|
| **Status** | ✅ Implemented — dense byte classifiers, bounded multi-state transition tables and native SWAR byte classification |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/SwitchFormation.cs`, `Ir/Passes/FsmCompilation.cs`, `Ir/Passes/FsmTransitionCompilation.cs`, `Ir/Passes/FsmPackedClassification.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Gate** | `--optimize` with SPEED objective |
| **Verified by** | `FsmCompilationTests`, `StaticDispatchOptimizationTests`, `FsmTransitionCompilationTests`, `FsmPackedClassificationTests`, `FsmSourceEquivalenceTests` |
| **Related** | [O0029](O0029-select-jump-table.md), [O0154](O0154-swar-search.md), [O0335](O0335-perfect-hash-data.md) |

## The idea

Character-classification chains — repeated mutually exclusive tests on one byte — are a state machine
written as branches. Recovering the chain as one dispatch exposes its semantics; when many byte values
collapse to only a few outcomes, a **256-entry class table** then turns classification itself into one
indexed load plus a compact dispatch over class ids.

That representation is deliberately target-neutral. Sparse switches remain switches so the target can
still choose a range test, membership mask, jump table, perfect hash or decision tree instead of paying
256 bytes for a table that would buy little.

## Implemented

`SwitchFormation` first recognizes side-effect-free classification chains over one integer/byte subject,
including equality, ranges and supported Boolean combinations, and enumerates bounded sets into an
`IrSwitch` while preserving source-order / first-match semantics.

For an 8-bit switch, `FsmCompilation` then evaluates the recovered dispatch over **all 256 input bit
patterns** using `IrSwitch.TargetFor`. The resulting destination for each pattern is assigned a compact
byte class id and materialized as a private `.fsm.*` constant table. The original wide switch becomes:

```text
input byte
  -> zero-extend index
  -> load class = table[index]
  -> compact switch(class)
```

The exhaustive 256-value construction is the equivalence proof: explicit cases, the default path and
signed spellings such as `-1`/`255` all use the same fixed-width switch semantics as the original IR.

A table is emitted only when it has a plausible speed payoff: at least 16 explicitly named byte values,
no more than 16 destination classes, and at least a 2:1 reduction from named values to classes. Smaller
or highly fragmented classifiers stay in `IrSwitch` form for target-specific lowering.

## Applies to

```basic
IF c >= "0" AND c <= "9" THEN
  ...
ELSEIF c >= "A" AND c <= "Z" THEN
  ...
ELSEIF c >= "a" AND c <= "z" THEN
  ...
END IF
```

where the lowered tests are mutually exclusive checks of the same byte-valued subject.

## Multi-state transition tables

**Must:** given an integer state dispatch with contiguous explicit states 0 through N-1 (2–15)
and a default, whose arms are exclusive switches on the same already available byte, compile the
transition relation when every leaf either returns a constant next state or branches to a common
join with one constant next-state phi. The default may also be a constant leaf. All leaf values
must fit one byte of storage (or be nonnegative byte values widened to a word). Retain the full
bit pattern of signed byte states and inputs. Unknown states must select the original default row.

For each explicit state and the default, enumerate every input bit pattern using
`IrSwitch.TargetFor`. Store the next-state byte at `row * 256 + input`; select row N for an
out-of-range state by unsigned comparison before forming the index. The index is bounded by
4095. The replacement is a single next-state load followed by the original return or join,
with the phi's incoming edges repaired. No state/input load may be moved across a branch.

**Given** distinct state rows with dense input dispatch, **when** optimizing for speed,
**then** the original nested switches are replaced with a bounded transition table and every
entry agrees with the original branch relation, including the default state and high-bit inputs.

**Given** extra predecessors, address-taken blocks, observable arm instructions, incompatible
phi shapes, sparse dispatch, or the size objective, **when** compiling, **then** the multi-state
rewrite is declined. The existing independent byte classifier remains available.

**Should:** reuse the original classifier and target-neutral IR; require at least two input
switch rows and 32 named byte patterns across them to amortize the static data.

**Could:** compress equivalent input columns when a target cost model justifies the extra load.

## Packed byte classification

**Must:** given a native SPEED counted loop surviving earlier unrolling over two distinct non-escaping local byte arrays, starting
at zero, with a known even trip count of at least 16, where each iteration reads one input byte and
stores a zero/one classification at the same index, compile unsigned threshold comparisons (and
signed sign-bit tests) two bytes at a time. Both arrays must contain the entire interval.
No other loop work, escapes, address-taken blocks, or loop-carried state beyond the index is allowed.
Retain the scalar loop if any proof fails, including an odd trip count or an unrecognized predicate.

For two packed input lanes, mask their low seven bits with `0x7f7f`, then add a replicated bias.
For threshold K below 128 the bias is 128-K and the result is ORed with the original high bits;
above 128 the bias is 256-K and the result is ANDed with the original high bits. Each lane's
sum is at most 254, so carries cannot cross lanes. Mask with `0x8080` and shift right seven
to obtain independent zero/one results; for K=128 only the mask and shift are needed. Invert
with `0x0101` for the complementary relation. Use one word load/store and advance the counter
by two, preserving the original final counter.

**Given** a qualifying loop, **when** compiling for native speed, **then** the packed expression
must agree with both independent scalar classifications for all 65,536 possible input pairs.
**Given** a short, odd, aliased or out-of-bounds loop, **then** retain the scalar path.

**Won't:** speculate on aliasing, input bounds or side effects, widen memory-mapped/device accesses,
or parallelize a state-dependent transition recurrence. General SIMD gathers, scalar tails for odd
trip counts and other classification functions are future extensions.

The packed arithmetic is derived independently from the per-lane unsigned comparison identity;
see also [Daniel Lemire's SWAR classification discussion](https://lemire.me/blog/2025/04/13/detect-control-characters-quotes-and-backslashes-efficiently-using-swar/).

Reference: the table-driven DFA and alphabet equivalence-class model in the
[flex manual](https://android.googlesource.com/platform/external/flex/+/refs/heads/build-tools-release/doc/flex.texi).
The transition table here is independently derived from the repository's IR semantics, not
adapted from external implementation code.
