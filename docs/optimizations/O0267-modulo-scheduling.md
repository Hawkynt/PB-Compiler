# O0267 — Modulo scheduling

| | |
|---|---|
| **Status** | ✅ Implemented (bounded modulo scheduler and guarded word-integer groups; general expansion remains O0128) |
| **Source** | `Backend/ModuloScheduler.cs`, `Ir/Passes/ModuloUnroll.cs`, `Ir/Passes/LoopUnroll.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Tests** | `Backend/ModuloSchedulerTests.cs`, `Ir/ModuloUnrollTests.cs` |
| **Stage** | Scheduler |
| **Related** | [O0128](O0128-software-pipelining.md), [O0175](O0175-critical-path-scheduling.md), [O0174](O0174-target-cost-models.md) |
| **Split from** | [O0128](O0128-software-pipelining.md) |

## The idea

The general form of software pipelining: choose an **initiation interval** II —
one new logical iteration started every II cycles — and schedule the loop body so
that no resource is oversubscribed *modulo* II. The kernel then executes
overlapping stages of several iterations at a steady rate.

Where [O0128](O0128-software-pipelining.md) is the shape (prologue, kernel,
epilogue), this is the algorithm that decides what goes where.

## Applies to

Any loop whose body has enough independent work to overlap — typically an
elementwise array computation with a multiply or a memory latency to hide.

## What it needs

- A **resource model**: units, issue widths, latencies — per target
  ([O0174](O0174-target-cost-models.md)). The minimum II is bounded from below
  by both the resource usage and the loop-carried dependency chain, so the model
  is not optional.
- Registers for the values in flight across stages
  ([O0058](O0058-386-register-allocation.md)), and modulo variable expansion
  where a value's lifetime exceeds II.

## Scheduling contract

**Must:** given a single-iteration dependence graph, with producer, consumer, minimum
latency and iteration distance on each edge, find a periodic schedule satisfying
`time[consumer] - time[producer] >= latency - distance * II`. Each operation
reserves one issue slot and its execution resource for its occupancy duration;
reservations wrap around the II, including those from previous iterations.
Resource demand / capacity (rounded up), issue width, and recurrence feasibility
bound the candidate II. Try increasing IIs up to the caller's limit. An impossible
or excessively expensive search returns no plan rather than an illegal schedule.

**Must:** use target-specific representative issue, execution and latency costs;
keep the algorithm independent of instruction selection and CFG mutation. Return
cycle offsets and the number of distinct versions of each produced value needed
for its overlapping uses (conservatively including coincident read/write cycles).
A dependency that only orders effects does not imply a live value.

**Should:** be deterministic, accept distance-zero and loop-carried edges,
including self-recurrences, and bound compile-time work.

**Could:** improve the search heuristic and refine target resource tables using
measurements.

**Must (production slice):** under native SPEED on a Pentium or later target,
reuse O0063's guarded four-copy runtime unroll. For straight-line, pure word
integer arithmetic, extract same-iteration SSA edges and distance-one phi edges,
then order the four copies by absolute scheduled cycle. Keep their distinct SSA
values (finite modulo variable expansion), original remainder/zero-trip guard,
and post-group phi values. Decline if the order does not overlap iterations,
violates a cloned SSA dependency, or exceeds six simultaneously live word
values within the group. No speculative execution beyond a guarded group.

**Won't (O0128):** arbitrary memory and trapping operations, rotating registers,
or a continuously overlapped kernel across group boundaries. Those require
additional legality proofs and general prologue/kernel/epilogue generation.

### Observable behaviour

- Given independent pipelined resources and a long-latency chain, when scheduling,
  then its operations overlap across iterations at the resource-bound II.
- Given a loop-carried recurrence, then its latency and distance constrain II,
  including a recurrence made of several edges.
- Given a non-pipelined resource, then reservations never overlap beyond capacity,
  including across the modulo boundary.
- Given an impossible recurrence or a resource conflict within the caller's II
  limit, then no schedule is returned.
- Given a producer with uses spanning several iterations, then the plan reports
  enough distinct versions; ordering-only dependencies require none.

Reference: B. R. Rau, *Iterative Modulo Scheduling: An Algorithm for Software
Pipelining Loops*, MICRO-27 (1994),
[paper](https://web.eecs.umich.edu/~mahlke/courses/583f12/reading/rau_micro94.pdf).
LLVM's Apache-2.0-with-LLVM-exceptions MachinePipeliner is a reference for the
separation between scheduling and expansion. The small bounded constraint
solver here is independently derived from the mathematical constraints; no
upstream implementation code is reused.

## Current implementation

`ModuloScheduler.TrySchedule` consumes explicit operations, dependence edges and
resource capacities. It starts at the resource lower bound, rejects positive
recurrence cycles, assigns modulo phases with a reservation table, and solves
integer stage difference constraints. It reports cycle offsets and conservative
value version counts without modifying the input graph. `ModuloOperation.For`
and `ModuloResourceModel.For` derive representative costs from `TargetCost`.
The search is limited to 32 operations, 256 cycles of II, 1024 edges and a bounded
number of search nodes; larger graphs decline. It does not claim optimality
when the search budget is exhausted. Data edge latency must cover the producer's
result latency; effect edges can instead express only ordering constraints.

The graph tests verify scheduling constraints. Integration tests exercise the
existing runtime unroller with a target model and verify SSA validity, guards,
iteration order overlap, and decline for effectful bodies.

The native SPEED pipeline supplies its target model to the existing O0063
runtime unroller. For admitted pure word-arithmetic groups, the four already
cloned iterations are interleaved by scheduled absolute time, without changing
the zero-trip guard, remainder loop, or carried values. The finite expansion
reuses SSA names as separate versions and rejects excessive local live-value
pressure. Older targets, SIZE/default objectives, unsupported operations and
unprofitable or infeasible schedules keep the original unrolled order.

The portable dialect test compares emitted program output in both optimizer
modes; it does not replace the external dialect-oracle corpus or establish
cycle-accurate speedups. General continuous software pipelining is O0128.
