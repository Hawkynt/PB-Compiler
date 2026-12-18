# O0128 — Software pipelining and modulo scheduling

| | |
|---|---|
| **Status** | ✅ Implemented for bounded independent word loops (general modulo scheduling: [O0267](O0267-modulo-scheduling.md)) |
| **Source** | `Ir/Passes/SoftwarePipelining.cs`, `Ir/Analysis/IrLoopDependenceAnalysis.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Tests** | `SoftwarePipeliningTests`, `SoftwarePipelineExecutionTests` |
| **Stage** | Scheduler |
| **Related** | [O0127](O0127-loop-interleaving.md), [O0038](O0038-instruction-scheduling.md), [O0174](O0174-target-cost-models.md) |
| **Split into** | [O0267](O0267-modulo-scheduling.md) |

## The idea

Restructure a loop so that different **iterations** occupy different pipeline
stages at the same time: a prologue that starts the first iterations, a
steady-state kernel where iteration *n* stores while *n+1* computes and *n+2*
loads, and an epilogue that drains.

**Modulo scheduling** is the general form: choose an initiation interval II
(one new logical iteration every II cycles) and schedule the body so that no
resource is oversubscribed modulo II.

## Applies to

```basic
$OPTIMIZE SPEED
DIM i%, a%(0 TO 999), b%(0 TO 999), c%(0 TO 999)
FOR i% = 0 TO 999
  c%(i%) = a%(i%) * b%(i%)
NEXT
```

## General shape (schematically)

```
prologue:   load a0,b0
kernel:     load a(n+1),b(n+1) ; mul n ; store c(n-1)
epilogue:   mul 999 ; store c(998) ; store c(999)
```

## General scheduling requirements (O0267)

- A **resource model** (which units, how many, what latency) — that is the whole
  content of the transformation, and it is per target
  ([O0174](O0174-target-cost-models.md)). On an 8086 there is one execution unit
  and one bus unit, so the achievable II is trivially bounded and the payoff is
  small; on a superscalar target it is large.
- Registers for the in-flight values (each stage holds its own copy), so it is
  downstream of [O0058](O0058-386-register-allocation.md).
- Correct prologue/epilogue generation for **any** trip count, including the
  degenerate ones where the pipeline never fills — plus PB's exact post-loop
  counter value.

## First implementation contract (O0128)

Must: form a two-stage software pipeline for a straight-line, constant-trip,
ascending unit-stride signed INTEGER loop on a Pentium-or-later native SPEED
target. The first stage reads and computes the element value;
the second commits the store through a carried, two-byte-stride destination pointer. A prologue computes iteration zero, the kernel
reads iteration n, commits n-1, then computes iteration n, and an epilogue commits the last result.
The counter still exits at precisely the scalar loop's final value. Only a
single ordinary word store and one or two ordinary word loads are admitted;
all addresses must be affine, within compiler-owned near global or entry-allocated stack storage, with
no loop-carried memory dependence. Distinct source/destination objects are
required. Unknown trip counts, zero/short trips, possible wrap, side effects,
error handlers, inline assembly, escaping body values, and other shapes keep
their original loop. This is a fixed two-stage schedule, not a general
resource reservation algorithm: general modulo scheduling remains O0267.

Should: leave size, balanced and pre-Pentium targets unchanged; keep only one carried destination address and allow the
existing scheduler and allocator to lower the new SSA values. Could: extend
to more stages or runtime trip counts once their legality and pressure can
be proved. Won't: introduce speculative loads, a new runtime or dependency,
or claim cycle gains without hardware measurements.

### Behaviour

- Given a qualifying loop, when pipelined, then the prologue, kernel and
  epilogue each perform their prescribed stages, each element is written once
  in original store order, and the final counter is unchanged.
- Given a short loop, a loop-carried dependence, out-of-bounds or unknown
  addresses, or a target not requesting the speed trade, when considered,
  then its original CFG and instructions remain unchanged.
- Given the same program in each compiler dialect, when compiled in either
  optimizer mode, then its observable bytes agree with the scalar reference.

Reference: [B. R. Rau, *Iterative Modulo Scheduling: An Algorithm for Software
Pipelining Loops*, MICRO 1994](https://web.eecs.umich.edu/~mahlke/courses/583f12/reading/rau_micro94.pdf)
(algorithmic description only); [TI C7000 Optimization Guide](https://software-dl.ti.com/codegen/docs/c7000/optimization_guide/5_understand_opt/compopt_under_pipelining.html)
(pipeline fill/kernel/drain). The transformation
is independently implemented in the repository's SSA model; no external
implementation code is incorporated.
