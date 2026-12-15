# O0339 — Memory routine specialization by size

| | |
|---|---|
| **Status** | ✅ Implemented — scalar budgets, counted native-width REP kernels, late aggregate precedence and generic fallback |
| **Stage** | Mid-end + x86 machine combine + emitter/runtime |
| **Source** | `Ir/Passes/MemoryRoutineSpecialization.cs`, `CodeGen/TargetCost.cs`, `Backend/MachineCombiner.cs`, `Backend/InstructionSelector.cs`, `Runtime/DosRuntime.Memory.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Gate** | `--optimize`; counted REP requires SPEED; DWORD accesses additionally require `$CPU 80386` or later |
| **Verified by** | `LibraryAndMemoryIdiomTests`, `O0339MemoryRoutineSpecializationTests`, `TargetCostTests`, `BackendRuntimeCallTests`, `OptimizerTests` |
| **Related** | [O0330](O0330-library-call-recognition.md), [O0242](O0242-movsd-block-copy.md), [O0174](O0174-target-cost-models.md) |

## The idea

One copy routine is wrong for every size. Tiny known transfers can be cheaper as
straight-line accesses, medium transfers benefit from widened REP/block moves,
and large or unknown transfers belong in the runtime.

## Implemented v3

`MemoryRoutineSpecialization` runs after the ordinary middle-end has had its last
chance to scalarize or delete an aggregate copy. It expands only nonvolatile,
constant-size LLVM `memcpy`/`memset` calls and keeps far-pointer operations in the
runtime.

The profitability boundary is expressed in **scalar stores rather than raw
bytes**, following LLVM's `MaxStoresPerMemcpy` / `MaxStoresPerMemset` target-lowering
contract: consume the widest legal scalar first, use smaller accesses for the
tail, and refuse the inline form once the target's store budget is exhausted.
The targetless overload deliberately retains the conservative 8086 policy so a
standalone IR consumer never silently assumes a newer CPU.

`TargetCost` currently supplies this policy:

| CPU tier | scalar width | `memcpy` stores | constant `memset` stores |
|---|---:|---:|---:|
| 8086 | 16 bit | 3 | 4 |
| 80286 | 16 bit | 4 | 6 |
| 80386 | 32 bit | 4 | 8 |
| 80486 | 32 bit | 6 | 12 |
| Pentium / P6 | 32 bit | 8 | 16 |

`$OPTIMIZE SIZE` clamps the later targets to four copy stores and eight constant
fill stores. It does **not** reduce scalar width: an i386 remains capable of a
DWORD move even when bytes are the objective.

### Copy plans

The plan is widest-first. Examples:

- six bytes on an 8086: `2 + 2 + 2`;
- eight bytes on a 286: `2 + 2 + 2 + 2`;
- seven bytes on a 386: `4 + 2 + 1`;
- sixteen bytes on a 386: `4 + 4 + 4 + 4`; seventeen bytes exceeds that tier's
  four-store budget and remains a memory intrinsic;
- twenty bytes fits the P6 SPEED budget but exceeds the P6 SIZE clamp.

Every `memcpy` load remains immediately paired with its store at IR level, so at
most one copied scalar is live at a time. The machine combiner then recognizes
the selector's exact private word-pair form of an i32 load/store and rejoins it
into one DWORD load plus one DWORD store on optimized 386+ targets. Both word
halves must have exactly one definition and one use, and the two memory operands
must be adjacent views of the same cell; ordinary LONG values therefore keep the
backend's baseline word-pair representation and ABI.

### Fill plans

A constant byte is splatted at compile time into the target's widest scalar:
`5Ah` becomes `5A5Ah` on the 8086/286 and `5A5A5A5Ah` on the 386+. A 32-byte
constant fill therefore fits exactly in the 386's eight-store budget; 33 bytes
does not.

A dynamic byte deliberately stays byte-wise with a fixed four-store ceiling on
every tier. Building a repeated word or dword from a runtime byte would add
arithmetic and register pressure just to make the store wider.

When a 386 constant fill reaches selection outside the SPEED residency policy,
an i32 constant is represented as two adjacent word-immediate stores. The target
machine combiner rejoins only matching repeated-word pairs into one DWORD
immediate store, so DWORD **legality** follows `$CPU`, not the separate policy for
keeping general LONG values resident in 32-bit registers.

## Implemented v4 — counted medium transfers

**Must:** preserve every observable byte and the existing scalar budgets; for SPEED
on x86-16, select a counted native-width REP kernel for nonvolatile, known-size
copies/fills of directly named stack or data objects when the byte count is an
exact multiple of the native width, at most 128 bytes, and exceeds the existing
scalar store budget.
The selector divides the byte count at compile time. The specialized runtime
entries receive a count of complete words (8086/286) or DWORDs (386+), not bytes.
No run-time division or tail handling is needed in this form. Fill broadcasts the
low byte into the entire accumulator before STOS, including nonzero values.

**Should:** give aggregate scalar replacement one final opportunity after the
late module transforms and before expanding generic memory operations; promote
the resulting slots to SSA and delete dead instructions. Keep the existing
ordinary byte-count ABI for uncertain sizes, odd tails, far/derived/unknown
addresses, volatile calls, SIZE and nonoptimized builds.

**Could:** refine profitability using measured cycle counts, including alignment
penalties on later cores. Real-mode x86 permits unaligned word/DWORD transfers;
the complete-unit policy makes no assumption that pointers are aligned.

**Won't:** introduce new external dependencies, new portable IR intrinsics,
change the existing segmented byte-count ABI, or claim hardware benchmarks
without measured evidence.

### Given / when / then

- Given a direct nonvolatile whole-unit transfer above the scalar budget, when
  selected for SPEED, then the native-width runtime receives a unit count.
- Given a tiny transfer, an odd tail, volatile memory, an unknown size/address,
  SIZE or optimization off, when selected, then the existing path survives.
- Given a medium constant or dynamic byte fill, when executed, then every byte
  is replicated exactly, and neighbouring bytes are untouched.
- Given a late scalarizable aggregate, when the final memory pass runs, then
  aggregate scalarization takes precedence over byte-wise open coding.

The REP threshold is a conservative static cost rule, not a measured hardware
crossover. It deliberately reuses the established copy/fill store budgets;
dynamic-byte fills use the constant-fill budget as an additional setup allowance
for the broadcast. The existing byte-count runtime handles other sizes and
arbitrary tails. The Intel 80386 Programmer's Reference Manual §3.6.3 describes
the unit-count semantics of MOVS/STOS; LLVM's target-lowering store budget API
remains the reference for the scalar limit. No implementation code is reused.

## References and licensing

The threshold shape is based on LLVM's documented target-lowering contract, not
on copied implementation code:

- LLVM `TargetLowering.h`, `MaxStoresPerMemcpy` / `MaxStoresPerMemset`:
  <https://llvm.org/docs/doxygen/TargetLowering_8h_source.html>
- LLVM Language Reference, volatile memory accesses:
  <https://llvm.org/docs/LangRef.html#volatile-memory-accesses>
- Intel 80386 Programmer's Reference Manual, `MOV` (`r32,r/m32` and `r/m32,r32`)
  for the native DWORD forms; §3.6.3 for counted string operations:
  <https://www.ardent-tool.com/CPU/docs/Intel/386/manuals/prref386/s03_06.htm>.

LLVM is Apache-2.0 WITH LLVM-exception. The Intel manual is used as the ISA
specification. O0339 is independently implemented; no external implementation
code was copied or translated.

## Applies to

```basic
TYPE Point
  x AS INTEGER
  y AS INTEGER
END TYPE
DIM a AS Point, b AS Point
b = a                        ' 4 bytes: straight-line scalar moves are eligible
```

On `$CPU 80386` and later, a qualifying four-byte scalar transfer can become one
native DWORD load/store pair; the same source on an 8086/286 remains word-based.

## Further tuning and verification

The 128-byte ceiling is a conservative static bound, not a measured crossover:
large transfers retain the ordinary runtime and its optional vector prefix.
Hardware timing and future alignment-sensitive target policies are follow-up
work, not prerequisites for correctness on real-mode x86. The focused tests
exercise machine-call counts and execute both word and DWORD kernels in the
in-repository emulator with nonzero fill bytes, unaligned addresses and sentinel
bytes. The dialect oracle matrix remains the independent behavioral gate.
