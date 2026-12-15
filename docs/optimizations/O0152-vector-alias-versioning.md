# O0152 — Runtime dependence-check versioning

| | |
|---|---|
| **Status** | 🟡 Partial — constant-trip near-memory loops; segmented arrays and runtime trip counts remain scalar |
| **Source** | `Ir/Passes/PackedLoopVectorization.cs`, `Ir/Passes/LoopVersioning.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Verified by (test coverage)** | `PackedLoopVersioningTests`, `AutoVectorizeTests` (existing packed kernels) |
| **Stage** | Emitter |
| **Related** | [O0026](O0026-auto-vectorization.md), [O0171](O0171-alias-analysis.md), [O0130](O0130-trip-count-versioning.md) |

## The idea

Vectorizing `c(i) = a(i) + b(i)` is only legal if `c` does not overlap `a` or
`b` in a way that makes the vector order differ from the element order. When the
compiler cannot prove non-overlap statically — dynamic arrays, arrays reached
through pointers, `BYREF` parameters — it can **test at run time**: compare the
pointer ranges, run the vector path if they are disjoint and the scalar path
otherwise.

## Applies to

```basic
SUB AddArrays(a%(), b%(), c%(), BYVAL n%)
  DIM i%
  FOR i% = 0 TO n%
    c%(i%) = a%(i%) + b%(i%)      ' the caller may have passed the same array twice
  NEXT
END SUB
```

## Today

The example is not yet vectorized: array parameters arrive as segmented
runtime descriptors, and the trip count is not constant. The near-memory
constant-trip subset now preserves the scalar loop behind a range check.

## Guard shape

```asm
    ; if (c+len <= a or a+len <= c) and (c+len <= b or b+len <= c)
    ...
    jbe     VectorPath
    jmp     ScalarPath
```

## Remaining dependencies

- The **range test** itself (base + length comparisons), which is cheap — the
  cost is the duplicated loop body, so a code-size budget applies.
- Static alias facts first ([O0171](O0171-alias-analysis.md)): most arrays *are*
  provably distinct, and the runtime check should only be emitted for the ones
  that are not.
- The same versioning machinery [O0130](O0130-trip-count-versioning.md) needs,
  so the two should share one implementation.

## Acceptance specification

**Must:** For a profitable O0026 counted 16-bit elementwise loop, prove the
write/read ranges independent statically or emit a runtime versioning guard.
Use half-open byte ranges covering the complete trip, not just the first
element or one vector. A possible address wrap or overlap selects the
unchanged scalar loop. Read/read overlap does not matter. Exact same-index
access to a proven object remains legal for the existing unchecked kernel.
Preserve the final induction value and exit SSA operands on both paths.

**Should:** Share range-disjointness predicates with O0306 and avoid redundant
checks for statically distinct storage. Only the existing SPEED/SIMD gate
may introduce a packed version; keep the constant-trip profitability threshold
and at most one extra packed block.

**Could:** Extend the same guard to descriptor-backed segmented arrays once
their segment and complete affine addresses can be represented safely.

**Won't:** Invent a flat address for a DOS far pointer, speculate through
bounds/error checks, or implement O0130's unknown-trip-count vectorization
as part of the near-memory slice.

### Observable scenarios

- Given three invariant near bases and a profitable constant trip, when the
  destination's range is disjoint from both sources, then execute the packed
  kernel; touching endpoints count as disjoint.
- Given a destination overlapping either source (including a shifted overlap),
  or a range crossing the 64 KiB segment boundary, when entering the loop,
  then execute the original scalar loop in its original element order.
- Given disjoint statically identified objects, when compiling the loop,
  then emit the existing unguarded packed call.
- Given an unsupported address form or too few elements, when compiling,
  then retain the scalar loop.
- Given a live induction value or exit phi, when either version completes,
  then the joined SSA value equals the original loop's result.

Reference: [LLVM vectorizer — runtime checks of pointers](https://llvm.org/docs/Vectorizers.html#runtime-checks-of-pointers).
The documentation (Apache-2.0 with LLVM exception) describes the observable
algorithm; no LLVM source is copied or translated.

## Implemented near-memory slice

The native packed pass proves two-byte induction structurally in modular
16-bit address arithmetic. For objects whose whole accesses are contained in
known allocations, it uses O0171 to keep the ordinary packed call. Otherwise
it widens each candidate's start to 32 bits and forms its exclusive end. The
shared O0306 range predicate proves both validity (end at most 65536) and
write/read disjointness. A failed predicate enters the original loop unchanged.
The packed path adds one exit predecessor and supplies the final induction
value to the exit's existing or newly joined SSA values.

The native SPEED/SIMD pipeline reserves matching memory-only versions for
this pass instead of first cloning them in O0306. No new runtime ABI or
external dependency is introduced. Checked overflow kernels retain their
existing statically safe path; segmented addresses and nonconstant trips are
still excluded.

## Segmented and variable-trip extension

- Given three explicit segment:offset element streams with invariant segments
  and affine 16-bit offsets, when their segments agree and the destination's
  complete range is disjoint from both sources, then call a packed kernel in
  that common segment and restore DS before returning. Different segments
  select the scalar path (different segment words alone do not prove
  physical non-aliasing).
- Given an invariant signed INTEGER limit and constant initial counter,
  when the mathematical trip count is at least the existing vector threshold
  and at most 32767, and the final counter fits INTEGER, then use that
  runtime count for the range guard, packed kernel and scalar tail.
  Zero/short trips and counter wrap select the unchanged scalar loop.
- Only invariant values already available at the entry edge may be used to
  reconstruct the first offset. No descriptor loads are speculatively hoisted
  across stores, calls, checks or other observable operations.

DOS procedure array arguments are valid caller-owned descriptors at entry.
Their existing private descriptor snapshot must be established before control
flow (after any stack probe), not lazily on the first syntactic access inside
a loop. Redimensioning and forwarded-call readback continue to update the
private cells. The runtime unroller must not consume promising signed-word
elementwise SIMD candidates before the late vectorizer can see them.
