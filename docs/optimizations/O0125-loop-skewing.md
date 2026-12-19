# O0125 — Loop skewing

| | |
|---|---|
| **Status** | 🟡 Partial — dependence-selected wavefronts for rectangular affine nests; wider dependence equations and vectorization remain |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/LoopSkewing.cs`, `Ir/Passes/LoopInterchange.cs` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/LoopSkewingTests.cs`, `tests/diff/SKEW125.BAS` (pb36 lane optimized; no off/on modes sidecar) |
| **Related** | [O0122](O0122-loop-interchange.md), [O0124](O0124-loop-tiling.md), [O0172](O0172-loop-dependence-analysis.md) |

## The idea

Some nests carry a **diagonal** dependence — each element depends on its
neighbours from the previous row — which blocks both interchange and
vectorization. Skewing the iteration space (running `j` from `i` rather than
from 0, and adjusting the accesses) turns the diagonal wavefront into a
rectangular one, after which the inner loop is dependence-free.

The canonical example is a relaxation or blur step, which is exactly the shape a
DOS-era graphics program uses for smoothing.

## Applies to

```basic
DIM g%(0 TO 199, 0 TO 319), i%, j%
FOR i% = 1 TO 198
  FOR j% = 1 TO 318
    g%(i%, j%) = (g%(i%-1, j%) + g%(i%, j%-1) + g%(i%, j%) ) \ 3
  NEXT
NEXT
```

## Implemented slice

The IR pass recognizes two-level rectangular nests with constant signed steps and computes exact
bounded distance vectors for affine accesses. It clips each diagonal to
the original rectangle, reconstructs the original coordinates and preserves
live-out FOR counters. Only ordinary in-bounds loads and stores on compiler-owned
objects are accepted. The proof is capped at 4096 outer iterations, 16 access
sites, 16 bytes per access and a bounded analysis work budget; unsupported
shapes are left unchanged.

The pass accepts integer division by a proven positive constant; potentially
trapping division or remainder is still rejected.

## What it needs

- Full **dependence-vector** analysis ([O0172](O0172-loop-dependence-analysis.md))
  — skewing is chosen from the dependence directions, so it cannot be done by
  pattern matching.
- The index rewriting must preserve the exact iteration set and the counters'
  post-loop values.
- It is the most analysis-heavy item in this family and only pays where
  vectorization follows, so it is downstream of
  [O0026](O0026-auto-vectorization.md) being generalized
  ([O0074](O0074-wider-vectorization.md)).

## Specification — wavefront schedule

**Must:** For a perfect, nonempty rectangular nest of two signed constant-step
counted loops, normalize the coordinates to zero-based iteration numbers
`x, y`. Prove every loop-carried memory dependence before changing order.
Use affine byte addresses (including access widths), distinct owned objects,
and exact bounded distance vectors for equal and unequal strides. The latter
may use a work-bounded enumeration of source rows, sink rows and source columns;
solve the remaining affine equation exactly rather than assume independence. An unknown
address, possible overflow, side effect, or unresolved dependence declines.
For each lexicographically forward distance `(dx,dy)`, choose the smallest positive integer `f` such that `f*dx+dy > 0` for
all cross-iteration conflicts. Require at least one original inner-carried
dependence to justify the rewrite. Decline if `f > M` (empty diagonals)
or any generated counter or bound could overflow.

Execute `s = 0 .. f*(N-1)+M-1` and
`x = max(0,ceil((s-(M-1))/f)) .. min(N-1,floor(s/f))`;
reconstruct the original counters as `start + step*index` from `x` and
`y = s-f*x`; require the intermediate products to fit their signed type.
The final wave is `f*(N-1)+M-1`; the exclusive test uses one more. This visits each point exactly once
and makes each wavefront independent. Preserve the final source counters
and all same-iteration instruction order. Reject any unproved counter or
address range, escaping body SSA value, or noncanonical control flow.

**Should:** reuse the counted-nest and affine recognition already used by
O0122; run in the middle-end loop optimization phase. Test both direct IR
and lowered BASIC with live-out counters and observable output.

**Could:** extend the work budget with symbolic MIV solvers and support richer CFGs.

**Won't:** promise SIMD generation for the transformed triangular loop or
speculate about unknown aliasing.

### Given / When / Then

- Given a rectangular in-place stencil with north/west dependences, when
  skewing runs, then the schedule is diagonal, the verifier accepts it, and
  output and final counters agree with the original.
- Given mixed forward and backward inner distances, when skewing runs,
  then it chooses a factor that puts every conflict on a later wave.
- Given a factor or generated bound that cannot be represented, when
  skewing runs, then the original nest remains unchanged.
- Given independent accesses, unknown effects, or arithmetic outside the
  supported range, when skewing runs, then it declines without mutation.

### Reference

Wolf and Lam, [*A Loop Transformation Theory and an Algorithm to Maximize
Parallelism* (1991)](https://suif.stanford.edu/papers/wolf91b.pdf), and the wavefront construction described in
[Tiling Nussinov's RNA folding loop nest with a space-time approach](https://pmc.ncbi.nlm.nih.gov/articles/PMC6480484/).
The mathematical schedule is independently implemented for this IR; no
external implementation code is reused.
