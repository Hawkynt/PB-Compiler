# O0319 — Automatic GPU offload

| | |
|---|---|
| **Status** | 🟡 Partial — first hosted array-chain slice implemented; general loop nests outstanding |
| **Stage** | Back end |
| **Source** | `Ir/Passes/AutomaticGpuOffload.cs`, `runtime/pbc_gpu.c` |
| **Tests** | `Ir/AutomaticGpuOffloadTests.cs`, `Ir/CBackendTests.cs` |
| **Related** | [O0311](O0311-parallel-loop-versioning.md), [O0172](O0172-loop-dependence-analysis.md), [docs/BACKENDS.md](../BACKENDS.md) |

## The idea

A large, regular, dependence-free loop nest over arrays is offloaded to a GPU,
including the transfer-cost analysis that decides whether the round trip is worth
it at all.

## Applies to

```basic
FOR y% = 0 TO 1079
  FOR x% = 0 TO 1919
    out&(y%, x%) = Blend&(a&(y%, x%), b&(y%, x%))
  NEXT
NEXT
```

— compiled through `--emit-llvm` for a modern host, not for DOS.

## What it needs

- Dependence and alias proofs at full strength
  ([O0172](O0172-loop-dependence-analysis.md)), a kernel-emission path in the
  LLVM back end, and a host runtime.
- **Transfer-cost analysis**: for anything short of a very large working set, the
  copy in and out dominates and the loop should stay on the CPU.
- Honest placement: this is an aspiration for the hosted back ends, not a DOS
  compiler feature — the same caveat as the rest of the parallel family, with the
  hardware distance at its maximum.

## First implementation slice

### Requirements (MoSCoW)

- **Must:** preserve the original CPU loop; offload only after complete O0172 dependence
  analysis, exact trip counts, in-bounds contiguous accesses and an explicit profitability gate.
  Without a device or OpenMP support, execute the original loop unchanged.
- **Must:** restrict the first kernel to straight-line, zero-based, unit-stride counted loops
  over three distinct mutable, compiler-owned 32-bit integer arrays (globals or fixed entry allocas). The expression
  starts with a load from the first input and applies 1–15 modular add, subtract, multiply,
  AND, OR or XOR operations with the corresponding element of the second input, then stores
  once to the output. No other effects, escaping values, checked arithmetic or unknown
  addresses are allowed. The final counter must not be observable.
- **Should:** use the existing hosted IR pipeline and a synchronous OpenMP target kernel,
  selected explicitly with `--gpu-offload` for optimized C/LLVM output only. No native DOS
  or other native target changes, and no new package dependency.
- **Could:** extend to arbitrary straight-line expressions, multidimensional loop nests,
  dynamic arrays, calibrated target costs and LLVM-generated device kernels.
- **Won't:** change floating-point rounding or speculate about aliasing, traps or bounds.

### Cost and runtime contract

The static gate requires at least 65,536 iterations and models a round trip of 12 bytes per
iteration (two 32-bit inputs and one output). The initial illustrative cost profile assumes
1 billion CPU operations/s, 4 billion device operations/s (including dispatch), 8 GB/s
transfer bandwidth and a 100 microsecond launch cost. Offload only when the estimated CPU
time strictly exceeds the estimated device time including transfer and launch. This is a
heuristic, not a measured hardware performance guarantee.

The hosted runtime entry `rt_gpu_try_chain` returns zero without writing output if
OpenMP target support or a default device is unavailable. Otherwise it executes a
synchronous target teams distribute parallel for, mapping only the two input slices to the
device and the output slice back. A packed sequence of 3-bit operation codes (1=add,
2=subtract, 3=multiply, 4=AND, 5=OR, 6=XOR) runs least-significant operation first.
All arithmetic uses unsigned 32-bit wraparound, including for signed BASIC storage.
OpenMP's own host fallback is semantically equivalent if the runtime chooses it.
An application using `OMP_TARGET_OFFLOAD=MANDATORY` accepts the OpenMP runtime's
failure policy.

### Hosted usage

```bash
pbc --emit-c --optimize --gpu-offload PROG.BAS -O prog.c
cc -std=c99 -O2 -fopenmp -I runtime -o prog prog.c \
  runtime/pbc_rt.c runtime/pbc_gpu.c -lm
```

For LLVM output, link the same runtime sources beside the emitted module. A GPU-enabled
OpenMP toolchain also needs its device-target options (for example Clang's
`-fopenmp-targets=nvptx64-nvidia-cuda` with the appropriate GPU toolchain). Without
device support the original CPU loop remains usable; even a build without OpenMP links.
The GPU runtime is an optional hosted companion, like `pbc_parallel.c`.

### Observable behaviour

- Given a sufficiently expensive independent loop with contiguous, disjoint arrays,
  when optimized with GPU preparation, then the IR calls the runtime and branches to the
  original loop on a zero result; a successful runtime call skips the original loop.
- Given a short or transfer-dominated loop, overlapping arrays, unknown/out-of-range
  addresses, or a counter visible after the loop, when analyzed, then no GPU call is inserted.
- Given a host without OpenMP, when the runtime entry is called, then it returns zero
  and leaves every output element untouched.
- Given the unoptimized or native pipeline, when compiled, then no GPU call is emitted.

### References

- [OpenMP 5.2 target construct](https://www.openmp.org/spec-html/5.2/openmpse85.html)
  (synchronous target execution and mapping).
- [CUDA C++ Best Practices Guide](https://docs.nvidia.com/cuda/cuda-c-best-practices-guide/index.html)
  (transfer costs and minimization).

Original implementation based on the published API semantics; no external implementation
code is reused.
