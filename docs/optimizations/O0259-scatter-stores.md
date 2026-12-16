# O0259 — Scatter stores

| | |
|---|---|
| **Status** | ✅ Implemented (AVX-512F, native x86 LONG stores) |
| **Stage** | Emitter |
| **Source** | `Ir/Analysis/ScatterLoopAnalysis.cs`, `Ir/Passes/ScatterStores.cs`, `Backend/X86Native/X86NativeCompiler.Function.cs`, `Backend/X86Native/X86Assembler.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Backend/ScatterStoresTests.cs` |
| **Related** | [O0151](O0151-gather-scatter.md), [O0172](O0172-loop-dependence-analysis.md) |
| **Split from** | [O0151](O0151-gather-scatter.md) |

## The idea

The write counterpart of a gather: one instruction stores N lanes to N
independent addresses, vectorizing loops that write through an index array.

## Conceptual example (scalar INTEGER form)

```basic
DIM i%, idx%(0 TO 999), src%(0 TO 999), dst%(0 TO 999)
FOR i% = 0 TO 999
  dst%(idx%(i%)) = src%(i%)
NEXT
```

## What it needs

- **Dependence analysis must prove no two lanes write the same address** within
  one vector step ([O0172](O0172-loop-dependence-analysis.md)) — otherwise the
  result depends on which lane wins, which the scalar loop defines by order and
  the scatter does not.
- Under `$ERROR BOUNDS`, every scattered index still needs its check in element
  order, which usually defeats the transform.
- Honest cost modelling: scatter is slow on every implementation that has it.

## Specification

### Priorities

- **Must:** preserve the scalar result and error ordering; never infer uniqueness from an incomplete
  dependence result. Select only on an explicit AVX-512F target, with optimization and SPEED enabled.
- **Must:** scatter only 32-bit values with 32-bit indices, in the flat protected-mode x86 back ends.
  Intel provides no 16-bit scatter; EVEX is not executable in real or virtual-8086 mode.
- **Should:** version a single-store counted loop over distinct, statically sized ordinary arrays.
  A read-only preflight proves every index in range and strictly increasing (hence lane-disjoint)
  before any vector store. Unknown, repeated or non-monotone indices use the unchanged scalar loop.
- **Should:** amortize setup and preflight over at least two 16-lane vectors; reuse the original
  loop for its remainder and observable final counter, including strength-reduced byte-offset phis.
- **Could:** extend the proof to non-monotone permutations, 64-bit values and better target-specific costs.
- **Won't:** introduce an EVEX instruction into a DOS image, widen an INTEGER store into a DWORD
  store, or bypass a bounds/error check. No new dependencies.

A zero-based LONG form that can qualify (with an explicit AVX-512 target) is:

```basic
DIM i&, idx&(0 TO 63), src&(0 TO 63), dst&(0 TO 127)
FOR i& = 0 TO 63
  dst&(idx&(i&)) = src&(i&)
NEXT
```

Recognition runs on canonical SSA before scalar storage narrowing can change the LONG array layout.
A native-only, conservatively effectful prefix call returns either the original start or the first
unprocessed index; the ordinary scalar loop remains responsible for everything thereafter.

The existing INTEGER example remains scalar. The preflight is intentionally conservative: it
accepts a monotone sparse index stream, not every possible permutation. Since the flat native
emitter currently spills SSA intermediates, the minimum-trip rule is a conservative structural
heuristic, not a measured microarchitectural crossover.

### Observable behavior

- Given a qualifying LONG copy and explicit AVX-512F/SPEED, when native code is emitted, then full
  vectors use VPSCATTERDD with a freshly initialized nonzero mask; a remainder uses the original loop.
- Given duplicate, descending, or out-of-range indices, when preflight fails, then no vector write
  has happened and the original loop starts at its original counter.
- Given an unknown alias, bounds/error control flow, a word store, fewer than two full vectors,
  optimization OFF, or a target without AVX-512F, then the scalar loop is retained.
- Given the same inputs in both optimizer modes, then observable results and the final counter agree.

### References

- Intel 64 and IA-32 Architectures Software Developer's Manual, volume 2, VPSCATTERDD and
  KXNORW; volume 3, AVX-512 architectural state and execution-mode restrictions:
  https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html
- LLVM vectorizer documentation (legality and scatter profitability):
  https://llvm.org/docs/Vectorizers.html

Instruction encoding is derived from the ISA specification; no external implementation code is reused.
