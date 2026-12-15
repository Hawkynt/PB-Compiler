# O0129 — Unroll factor from a target cost model

| | |
|---|---|
| **Status** | ✅ Implemented for the scalar counted-loop unroller |
| **Stage** | Mid-end policy |
| **Source** | `CodeGen/TargetCost.cs`, `Ir/Passes/LoopUnroll.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Verified by** | `TargetCostTests`, `LoopUnrollTests`, `PipelineSoundnessTests` and `tests/diff/DIFF26.BAS` (differential oracle gate) |
| **Related** | [O0007](O0007-loop-unrolling.md), [O0063](O0063-duff-unrolling.md), [O0174](O0174-target-cost-models.md) |

## Requirements

- Must: under SPEED, the native x86 target supplies its cost model to the SSA
  unroller. Preserve O0007's existing full-unroll budget; partial unrolling
  uses the existing tier and fetch-window policy instead of a fixed four
  copies. The targetless path retains its historical behavior.
- Must: choose only 1, 2, 4 or 8 for the partial transform. One means no
  rewrite. The power-of-two remainder mask must match the chosen factor.
- Must: estimate body bytes, live values and instruction latency before cloning;
  reduce the factor for pressure, expensive bodies or code growth. A known
  trip count limits the factor; prefer a divisor when one is available.
- Must: preserve the zero-trip path, direction, execution order, fixed-width
  counter end value and loop-carried state. Retain the existing unit-stride,
  straight-line and error-handler restrictions. SIZE and optimizer-off do
  not introduce partial unrolling.
- Should: reuse shared scalar-evolution trip-count facts for constant bounds
  that were not fully unrolled, and keep the existing IR growth limit.
  Preserve the counted-loop form for later vectorization and address induction
  when a newly eligible constant-trip loop contains indexed addresses.
- Could: refine the estimates with measured machine instruction sizes and
  scheduling data as [O0177](O0177-cycle-estimate-battery.md) lands.
- Won't: introduce a new vectorizer, unroll-and-jam, or speculative non-unit
  stride transformation; these have their own legality and policy work.

## Policy and observable behavior

Given a tiny canonical unit-stride loop with an unknown count, when compiled
for SPEED, an 8086 can choose two copies, a 386/486 four, and a Pentium/P6 eight.
Given a larger body, additional live values or expensive operations, the
factor can decrease; a body exceeding the fetch budget or containing an opaque
call stays scalar. This protects loop-carried register residency across calls.
Given a known count, a smaller divisible factor is preferred over a remainder
where possible, and a short loop stays on the full-unroll or scalar path.
The pre-existing SSA full-unroll limit is 16 trips, not the four/eight suggested
by the unwired `MaxFullUnrollTrips` query. Reducing that limit also changes
constant propagation and ALU selection, so O0129 leaves O0007's policy intact.
Newly eligible constant-trip indexed loops stay available to O0026 and O0030:
duplicating their body before those late passes destroys the shape they recognize.
See also LLVM's [transformation ordering](https://llvm.org/docs/TransformMetadata.html).

The target's existing two-argument query remains available to other consumers.
The scalar partial query restricts its answer to powers of two, so the
remainder is `trips AND (factor - 1)` in the original counter width.
The original O0063 prologue and main loop retain single entry points and
publish the same exit state. No source-visible reordering is permitted.

The policy uses a conservative IR estimate (four bytes per non-terminator body instruction,
a live-value pressure estimate, and representative target arithmetic latency)
rather than pretending to know final machine encodings before selection.
The existing 128-byte fetch window and 192-IR-instruction growth ceiling
remain independent bounds.

Given zero trips, each remainder, ascending and descending loops and an
observable accumulator/counter, when the transformed program runs, then
its output is identical to the scalar program. The differential oracle gate
covers both optimizer modes and dialects; hardware cycle improvements are
not an assertion of these semantic tests.

## Reference

LLVM's [target unrolling preferences](https://llvm.org/docs/doxygen/structllvm_1_1TargetTransformInfo_1_1UnrollingPreferences.html)
describe the separation of target profitability, trip counts and code-growth
limits. The policy and transformation here are derived from PB's existing
cost model and O0063 IR semantics; no external implementation is copied.
