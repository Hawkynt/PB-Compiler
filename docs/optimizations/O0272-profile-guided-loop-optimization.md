# O0272 — Profile-guided loop optimization

| | |
|---|---|
| **Status** | 🟡 Partial — loop trip collection from ordered IR traces and executable training probes, persistence, guarded peeling, adaptive unrolling, scalar/grouped versioning, guarded packed kernels and cold-loop alignment implemented; native training integration and full oracle verification remain |
| **Stage** | Mid-end policy |
| **Source** | `Ir/IrProfileMetadata.cs`, `Ir/Profiling/IrProfile.cs`, `Ir/Profiling/IrLoopTripCollector.cs`, `Ir/Profiling/IrLoopTripInstrumentation.cs`, `Ir/Passes/ProfileGuidedLoopOptimization.cs`, `Ir/Passes/LoopUnroll.cs`, `Ir/Passes/PackedLoopVectorization.cs`, `Runtime/DosRuntime.Packed.cs`, `Backend/MachineEmitter.cs` — collection, persistence and optimization policy |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/ProfileGuidedLoopOptimizationTests.cs`, `PowerBasic.Compiler.Tests/Ir/IrProfileTests.cs`, `PowerBasic.Compiler.Tests/Ir/IrLoopTripCollectorTests.cs`, `PowerBasic.Compiler.Tests/Backend/BackendProfileGuidedLoopTests.cs` |
| **Related** | [O0129](O0129-unroll-factor-cost-model.md), [O0130](O0130-trip-count-versioning.md), [O0268](O0268-profile-collection.md) |

## The idea

Unroll factors, vector widths, peeling decisions and loop versioning are all
guesses without trip-count data. A **distribution** — not just an average —
answers them properly:

| Observed trips | Right answer |
|---|---|
| almost always 0 or 1 | do not unroll; consider peeling the guard |
| a small constant | unroll fully ([O0007](O0007-loop-unrolling.md)) |
| large and variable | vectorize with a runtime tail |
| bimodal | version the loop ([O0130](O0130-trip-count-versioning.md)) |

## Implemented IR slice

`IrLoopTripCountProfile` carries the observed histogram itself rather than an
average. `IrProfileMetadata` attaches it to a loop header as side metadata: the
profile affects profitability, never SSA semantics, and clones do not inherit it.
The shared profile format can persist the histogram; native producer transport is
independent of these decisions.

For a canonical SSA loop, O0272 currently acts when:

- at least 32 loop invocations were observed,
- one non-zero trip count owns at least 90% of the samples,
- that dominant count is at most 8, and
- peeling the prefix stays within a 96-instruction growth budget.

It then emits that many **guarded** body copies before the original loop. Every
copy repeats the real loop test. A guard that fails enters the original header,
and after the peeled prefix the untouched loop handles all remaining iterations.
The profile is therefore only a speed hint: an accurate, stale, or flat-out wrong
histogram produces the same result. The tests deliberately run a profile claiming
three trips against loops that actually execute 0, 1, 3 and 12 iterations.

A broad/bimodal distribution is declined by the peeling policy instead of optimizing its average. For
example, 50% zero-trip plus 50% eight-trip has mean four, but O0272 correctly does
**not** treat it as a four-trip loop.

## Applies to

```basic
FOR i% = 0 TO n%             ' n% is 3 in 90% of runs and 30 000 in the rest
  ...
NEXT
```

— exactly the case where one static choice is wrong for one of the two
populations.

## Requirements (MoSCoW)

- **Must:** collect completed invocations of pre-tested natural loops from ordered CFG edge traces. A collector is scoped to one function activation; its caller provides the actual edges in order, and recursive/concurrent activations use separate instances. Entering edges start a count at zero, a completed latch edge increments it, and the normal header exit records it. Discard incomplete, overflowing or interrupted invocations rather than invent counts. Multiple nested loops are independent. The collector does not infer a histogram from aggregate edge counts.
- **Must:** provide target-independent training instrumentation for the same
  pre-tested natural loops. Count each activation in an SSA phi, increment on
  completed backedges, and send the stable function/block identity and exact
  count to a caller-supplied runtime sink on the normal exit edge. Use a
  signed 16-, 32- or 64-bit counter as supported by the target; an overflowing
  activation is marked invalid and is not reported. The sink owns transport
  and must not change program-visible state.
- **Must:** persist measured trip-count buckets by stable function/header identity in
  the shared IR profile. Preserve zero-trip observations, deterministic serialization,
  merging and compatibility with existing version-1 files without loop observations.
- **Must:** expose the shared profile input to the production DOS code generator and shared backend compilation options before optimization, with the same API as O0268. Compile and execute identical source with and without a loaded histogram across every advertised dialect and both optimizer modes; compare complete stdout and exit status.
- **Must:** given a matching histogram, consume it directly from the module profile;
  explicit object metadata takes precedence. A transformed header must not consume
  the original observations again. Missing, insufficient or unrepresentable data
  must leave static policy in place.
- **Must:** given at least 32 samples, choose runtime unroll factors from the
  distribution, not its mean. Try 8, 4 and 2 in descending order; a factor must fit
  the existing instruction budget and at least 90% of invocations must reach it.
  Otherwise leave the runtime loop rolled. Without sufficient observations keep
  the existing factor-four policy. All runtime guards and fixed-width arithmetic
  remain unchanged except for the power-of-two remainder mask.
- **Must:** preserve program semantics with inaccurate profiles, including zero,
  short and long actual trips. Runtime unrolling remains SPEED-only in production.
- **Must:** when no single unroll factor is profitable, recognize two separated
  populations: at least 20% each below a candidate factor and at or above four
  times that factor, with at least 90% combined coverage. In SPEED mode, select
  the largest factor fitting the budget including an additional scalar copy.
  Use the original entry comparison and unsigned runtime distance to select the
  scalar loop for counts below the factor, otherwise the existing remainder
  prologue and grouped loop. Both paths merge all loop-carried values.
- **Must:** for an otherwise legal packed 16-bit kernel, choose the widest
  supported vector width reached by at least 90% of invocations and the proven
  static count. Respect existing eight-element and checked-preflight minimums.
  Consider 64, 32 and 16 bytes on SSE2-or-later targets, and 8 only on MMX-only
  targets; no profile preserves the original widest-target decision. A smaller
  width selects a real width-specific DOS kernel with the same ABI and scalar tail.
- **Must:** in the DOS SPEED pipeline, a sufficiently profiled variable-bound
  packed loop may enter a packed kernel before the scalar unroller. Only
  canonical signed 16-bit, unit-step loops with a nonnegative constant start,
  invariant runtime limit, and provably affine in-range accesses to distinct
  compiler-owned arrays (or identical in-place accesses) qualify. Emit runtime
  lower and upper limit checks for the selected width and the proved capacity;
  zero, short, oversized and potentially wrapping counts enter the original
  scalar loop. The fast path passes the actual trip count to the existing
  kernel, which executes the scalar tail, and merges the final counter.
  Unknown legality never becomes a profile assumption.
- **Must:** preserve the target's normal loop alignment policy when a trip
  profile is missing or sparse. With at least 32 samples, suppress alignment
  when fewer than 10% of invocations execute two or more iterations. Carry
  this profitability hint through machine selection, rotation and cloning;
  never override the target's CPU and SPEED requirements.
- **Could:** refine thresholds using target cost measurements.
- **Won't (in this slice):** duplicate O0268's target-native instrumentation and
  profile-input transport, which are a separate change. The collector operates
  on ordered edge observations or direct completed-invocation observations.

The histogram records completed invocations, not total back-edge traversals; an
aggregate edge count cannot reconstruct a distribution. The optional JSON
`loopTrips` array has entries with `function`, `header`, `trips`, and `count`.
Each bucket is a nonnegative signed 64-bit trip count and unsigned 64-bit sample
count; duplicate entries are rejected on load. Merging saturates each bucket;
a histogram whose total cannot fit in 64 bits is ignored by policy.

## Behaviour to verify

- Given executable training probes, when the instrumented loop exits normally,
  then its sink receives the exact count, including zero, and its original computation is unchanged.
- Given ordered CFG observations from two completed invocations and an interrupted
  one, then the histogram contains only the completed counts (including zero).
- Given a persisted histogram, when loaded on the matching module and the early
  loop pass runs, then the same peeling decision is made as for object metadata.
- Given a large distribution, when runtime unrolling is enabled, then the
  selected factor reflects the observed population and the actual loop result
  is unchanged even when its actual bound differs.
- Given predominantly zero/one trips, then no runtime-unrolled body is emitted.
- Given separated short and long populations, then runtime dispatch selects a scalar
  or grouped version; stale profiles still preserve the source result.
- Given missing observations or fewer than 32 samples, then static policy remains.
- Given a SIMD-capable target and medium-trip observations, then the packed
  policy chooses a narrower supported kernel without changing its scalar tail.
  The production DOS image must contain the selected instruction encoding,
  not just an IR declaration; on an AVX-512 target a 16-byte or 32-byte choice
  must not emit the original 64-byte add kernel.
- Given a profiled runtime-bound MMX loop with an actual count of zero, seven,
  eight or 103, then the generated program contains a guarded packed call and
  preserves complete output against the scalar build, including the tail.
  Execute the packed path using the existing MMX-capable DOSBox runner.

## Remaining work

- Wire the completed-invocation sink into O0268's target-native file transport
  ([O0268](O0268-profile-collection.md), tracked separately in #388 / #673).
  The generic IR probe already supplies function ordinal, header identity and
  the exact count; aggregate native edge counters alone cannot reconstruct it.
- Verify exact output against the full dialect/oracle matrix and real target
  execution of the profiled packed kernels.


## Reference behaviour

The implementation is original and uses the profile only as a profitability oracle.
The policy was cross-checked against LLVM's profile-aware loop peeling/unrolling and
estimated-trip-count metadata, and GCC's documented profile-use loop optimizations.
No third-party implementation code was copied or translated. References: [LLVM LangRef, loop estimated trip count](https://llvm.org/docs/LangRef.html#llvm-loop-estimated-trip-count-metadata) and [GCC optimization options](https://gcc.gnu.org/onlinedocs/gcc/Optimize-Options.html). The implementation is original (documentation/reference behaviour only; no external dependency or license transfer).
