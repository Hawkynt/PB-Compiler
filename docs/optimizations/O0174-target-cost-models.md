# O0174 — Per-target cost models

| | |
|---|---|
| **Status** | ✅ Done (cost infrastructure; consumers land under their own optimization IDs) |
| **Source** | `PowerBasic.Compiler/CodeGen/TargetCost.cs`, `TargetCost.Encoding.cs` |
| **Tests** | `TargetCostTests`, `TargetCostReciprocalTests`, `TargetCostEstimateTests` |
| **Stage** | Compiler infrastructure |
| **Related** | [O0078](O0078-multiply-decomposition.md), [O0092](O0092-encoding-selection.md), [O0129](O0129-unroll-factor-cost-model.md), [O0147](O0147-vector-width-cost-model.md), [O0177](O0177-cycle-estimate-battery.md), [O0338](O0338-reciprocal-sequence-reuse.md) |

## The idea

An optimization is only an optimization **on a particular machine**. The targets
this compiler can emit for span four decades of microarchitecture, and their
rules contradict each other:

| Target | What actually costs | What is free |
|---|---|---|
| 8086 | instruction **bytes** (the 6-byte 8086 / 4-byte 8088 prefetch queue), memory accesses, taken branches, effective-address computation, `MUL`/`DIV` | independent work between a load and its use — the bus unit is the bottleneck |
| 80286/386 | as above, plus 32-bit ops become available | wider moves, hardware divide |
| 486 | microcoded instructions (`LOOP`, `ENTER`, `XLAT`), misaligned access | simple ops (1 cycle), aligned wide moves |
| Pentium | U/V pipe pairing, AGI stalls, partial-register writes | paired simple instructions |
| P6+ | micro-op count, decode width, false dependencies, branch misprediction | independent work that can overlap; register moves still cost execution resources on the original P6 — only explicitly tuned later cores eliminate eligible moves ([O0246](O0246-move-elimination-aware.md)) |
| SIMD targets | vector transitions, frequency throttling, shuffle chains | packed lane arithmetic |

Concretely: 8-bit sub-register packing ([O0058](O0058-386-register-allocation.md))
is a **win on an 8086 and a stall on a P6**; keeping a `CMP` adjacent to its
branch ([O0109](O0109-macro-fusion-placement.md)) is **required on a Core and
counterproductive on an 8086**, where filling that slot with independent work is
exactly right. Without a cost model, an optimization tuned for one is actively
dreadful on the other.

## Now

`TargetCost` (`CodeGen/TargetCost.cs`) is the model. A `CpuTier` (8086 → P6) and
a `CostObjective` (`Balanced`/`Size`/`Speed`) are derived from the `$CPU` floor
and `$OPTIMIZE` objective by `TargetCost.For(...)`; the code generator exposes it
as the `Cost` property. It answers the profitability questions the gated passes
need instead of a hard-coded tier threshold, and encodes the contradictions the
doc opens with:

- `PreferBranchless(armBytes, sideEffectFree)` — false on the predictor-less
  8086/286/386 (a not-taken branch is nearly free), true on a pipelined core only
  when the arms are small enough that running both beats a misprediction; never
  under a size objective. Backs O0094/O0108/O0248.
- `SubRegisterPackingProfitable` — true below the P6, false on it (the
  partial-register merge stall). Backs O0058.
- `HasRegisterMoveElimination` / `CanEliminateRegisterMove(bits)` — O0246's
  explicit rename capability and supported scalar GPR width. A CPU floor does
  not guarantee this feature; the allocator prices surviving moves and lost
  accumulator encodings before adopting a coalesced assignment.
- `MacroFusionMatters` / `CanMacroFuse` — Core-era ISA feature proxy under SPEED;
  distinguishes eligible compare/test forms and condition codes. Consumed by O0109.
- `Mul16Cycles`/`Div16Cycles`/`ShiftAddCycles` — the latencies that price the
  multiply/divide-decomposition rewrites (O0078/O0056) per tier.
- `X87MultiplyCycles`/`X87DivideCycles` and `PreferReciprocalReuse(type, count)` —
  representative x87-generation costs and the O0338 break-even query. The routed
  x86 SPEED pipeline passes this model into the middle end through
  `IIrArithmeticCostModel`; exact power-of-two reciprocal rewrites do not need a
  profitability permission because they preserve strict semantics and replace
  FDIV by the cheaper FMUL on every modelled tier.
- `MaxTraceDuplicationInstructions` — O0106's SPEED-only cap on additional IR
  operations when duplicating a trace tail; 2 on fetch-bound targets, 4 on the
  386 and 6 on later targets. SIZE and balanced decline code growth.
- `PreferIndirectCallPromotion(targetCount, totalCount)` — O0271's guarded-call
  code-growth decision. Legality remains in O0271, while the historical 30% policy
  is owned by `IIrCallCostModel`/`TargetCost`. Targetless callers use
  `IrDefaultCallCostModel`, which deliberately preserves that same threshold.

- `PreferEncoding` and `EncodingFormCost` — O0092 compares bytes, decoder pressure,
  micro-ops and serial costs for legal alternative forms. `PreferAccumulatorRegister`
  includes surviving word-copy costs, and the assembler and allocator consume
  these queries before layout. P6's 16-byte fetch width is a sequence lower bound,
  not exact instruction placement.

- `ChoosePackedIntegerWidth(tripCount, maximumBytes, checkedLoop)` — O0147's
  deterministic minimum-cost legal vector width; prices whole vectors, scalar
  remainder, transitions and vector footprint. Checked loops need two vectors.

The [O0175](O0175-critical-path-scheduling.md) scheduler also consumes
`GetScheduleCost`, which prices latency, execution-resource occupancy and
address-generation pressure for already legal instructions. It is an estimate,
not an exact hardware simulation, and does not change dependency legality.

- `LoopAccessCost(stride, accessBytes, vectorBytes)` — O0122 compares locality
  costs across adjacent dimensions, using representative cache-line sizes and
  a packed-width discount for contiguous accesses. Native pipelines supply
  the target model through `IIrLoopCostModel`; targetless use retains raw strides.

Live consumers now include `AlignHotLoops`, `PartialUnrollFactor`,
`PreferConstantMultiplyChain` (actual O0078 instruction count), `PreferReciprocalReuse`, `CanMacroFuse`, and guarded indirect-call
promotion through `IIrCallCostModel`. The x87 cycle properties
feed the reciprocal query internally rather than being second pass-level policy
entry points. Other answers below remain ready for their planned consumers.

Read the "backs O00xx" lines above as *what each answer is for*, not as wiring that
necessarily exists — the passes they name (O0058's sub-register packing and the branchless halves of
O0094/O0108/O0248) bring their own consumer when they land. The model is not the
blocker it is sometimes taken for: it is built, tested (`TargetCostTests`) and
ready.

One member is deliberately not consulted where it might look like it should be. The
branchless ABS that ships (`TryEmitBranchlessAbsIf`, O0249) does not ask
`PreferBranchless`, and should not: that predicate prices general if-conversion,
where running both arms buys you a mispredict you might not have paid, whereas
`cwd; xor ax,dx; sub ax,dx` is shorter *and* faster than the compare-and-branch it
replaces on every tier. An idiom that wins everywhere needs no cost question.
- `MaxFullUnrollTrips` — the four/eight-trip target preference is available, but
  O0007 retains its historical SSA full-unroll ceiling to preserve folding and
  instruction-selection behavior; O0129 consumes the partial query instead.
- `PreferLoopInstruction` and `PreferXlatInstruction` — compact versus decomposed
  sequences: LOOP is priced through O0092's `PreferEncoding`, XLAT by O0244's target
  execution work; both keep the compact form unless the objective is SPEED. Live
  consumers are the generated counted loops (`LoopWithDeadFlags`), the certified
  counted loops and the Horspool lookup in the DOS runtime.
- `PreferLeaveInstruction` and `PreferAllRegisterSave` — select compact frame and
  balanced register-save forms under SIZE where the emitter has proved legality.
  The P6 scalar copy budget also derives from load/store micro-op counts.
- `UnrollFactor(trip, bodyBytes)` — scales with the tier, clamps to the fetch
  window, and prefers a factor dividing the trip count. The scalar
  `PartialUnrollFactor(trip, bodyBytes, liveValues, latencyCycles)` query adds
  pressure and latency limits and returns only powers of two for O0129's mask.
- `AlignHotLoops` — the 16-byte hot-loop pad asks the model (speed objective on a
  486+) instead of hard-coding `OptimizeSpeed && (Cpu486 || Cpu586)`.

O0338 also demonstrates why the cost interface belongs above individual machine
instructions. A pair of divisions can be below the reciprocal break-even on an
8087-class FPU, while the same pair inside a four-trip counted loop becomes eight
dynamic divisions and is profitable once guarded hoisting pays the reciprocal
only once. The mid-end combines the target query with its exact `CountedLoop`
proof; the target model itself stays ignorant of CFG shape.

The model emits nothing, so consulting it never changes output on its own — only
a pass acting on an answer does, and every such pass stays `Optimize`-gated.

## Encoding, decoding and memory cost contract

**Must:** given a legal named 16-bit instruction form, when priced by any of the
six CPU tiers, return its exact unprefixed encoding length and representative
serial execution cycles; report decoded micro-ops on P6 only (null before P6).
Given a sequence, sum its costs without inferring legality, dependencies or
control flow. Given a decoder slot, report its capacity; given a known scalar
address and width, estimate the extra alignment or line-split cycles.

**Should:** distinguish accumulator, ModRM and sign-extended immediate forms;
distinguish a memory load, store and read-modify-write from register ALU work.
**Could:** extend the forms as consumers require them.
**Won't:** change emission, scheduling, register allocation or the differential
oracle here; implement the full annotated battery DSL under O0177.

`GetEncodingCost(X86Encoding)` prices the following forms in 16-bit code,
with no prefixes and a register-indirect [BX] memory operand where applicable.
Branches are taken (predicted on Pentium/P6); costs exclude wait states,
cache misses, address-size prefixes and front-end starvation. The existing
multiply/divide figures are reused. The serial estimate is a quality metric,
not a hardware simulator or a prediction of independent instruction throughput.

| Form | Bytes | P6 micro-ops | Serial cycles: 86 / 286 / 386 / 486 / P5 / P6 |
|---|---:|---:|---|
| MOV reg,reg | 2 | 1 | 2 / 2 / 2 / 1 / 1 / 1 |
| MOV reg,imm16 | 3 | 1 | 4 / 2 / 2 / 1 / 1 / 1 |
| XOR/ADD reg,reg | 2 | 1 | 3 / 2 / 2 / 1 / 1 / 1 |
| ADD AX,imm16 | 3 | 1 | 4 / 3 / 2 / 1 / 1 / 1 |
| ADD reg,imm16 (81) | 4 | 1 | 4 / 3 / 2 / 1 / 1 / 1 |
| ADD reg,imm8 (83) | 3 | 1 | 4 / 3 / 2 / 1 / 1 / 1 |
| INC/DEC reg | 1 | 1 | 2 / 2 / 2 / 1 / 1 / 1 |
| MOV reg,[BX] | 2 | 1 | 13 / 5 / 4 / 1 / 1 / 3 |
| MOV [BX],reg | 2 | 2 | 14 / 3 / 2 / 1 / 1 / 1 |
| ADD reg,[BX] | 2 | 2 | 14 / 7 / 6 / 2 / 2 / 4 |
| ADD [BX],reg | 2 | 4 | 21 / 7 / 7 / 3 / 3 / 4 |
| MUL / DIV reg16 | 2 | 3 / 4 | existing Mul16Cycles / Div16Cycles |
| LOOP rel8 | 2 | 4 | 17 / 8 / 11 / 7 / 5 / 8 |
| JNZ rel8 | 2 | 1 | 16 / 7 / 7 / 3 / 1 / 1 |

The micro-op figures are representative decoded operations, not retired
micro-ops; LOOP's four is the Intel appendix-C figure, not a promise of
single-cycle execution. The model's existing profitability policies remain
unchanged (notably the conservative 386 LOOP choice).

`DecoderWidth` is 1 through 486, 2 on Pentium (U/V), 3 on P6.
`ComplexDecoderMicroOps` is 4 on P6, null otherwise;
`SimpleDecoderMaxBytes` is 7 on P6 (conservative family limit), null otherwise.
`InstructionFetchBlockBytes` is 16 on 486 and later, null on earlier cores
(no cache-alignment policy). `CanUseSimpleDecoder(instructionBytes, microOps)` accepts lengths 1–15 and
positive micro-op counts; only P6 instructions of at most seven bytes and one
micro-op qualify for a simple slot. Earlier tiers return false (no such slot).
These are placement inputs, not a complete pairing or scheduling proof.

`DataCacheLineBytes` is 0 through 386 (no assumed on-chip cache), 16 on 486,
32 on Pentium/P6. `MemoryAccessPenaltyCycles(address, widthBytes)` accepts
nonnegative byte addresses and 1/2/4-byte scalar widths supported by the tier.
Through 386, crossing an aligned native bus word adds 4 cycles (8086/286)
or 2 (386DX heuristic); on 486/Pentium a naturally unaligned access costs 3
and a line split costs 6 instead; on P6 crossing an aligned dword costs 3,
a cache-line split costs 9 instead. Single-byte and aligned accesses cost zero.
These are conservative policy estimates; no assumptions about external cache,
wait states or page crossing. Invalid forms/addresses/widths are rejected.
All raw estimates are independent of SIZE/SPEED/Balanced.

### Verification and provenance

Given the same named forms, the estimator and optimizer share one model;
when the regression battery asks for a serial cycle sum, it must reproduce
the table above. In particular a taken LOOP is smaller than DEC/JNZ but the
latter wins on P6; four shift/add pairs beat MUL on 8086 but not P6. Decoder
and cache boundary tests include both sides of each threshold. O0177 can build
its larger source-annotation harness on this estimator without a second table.

Sources (factual hardware data, no implementation copied):
- Intel iAPX 86/88/186/188 User's Manual (1985), instruction timing and odd-word bus transfers.
- Intel 80386 Programmer's Reference Manual, [§17.2](https://pdos.csail.mit.edu/6.828/2018/readings/i386/s17_02.htm).
- Intel, [Optimizations for Intel's 32-Bit Processors](https://kib.kiev.ua/x86docs/Intel/Intel-OptimGuide/241799-002.pdf), cache/alignment guidance.
- Intel, [Architecture Optimization Reference Manual 245127-001](https://download.intel.com/design/PentiumII/manuals/24512701.pdf),
  §§2.11–2.17 (printed pages), appendix C (decode counts).
- Intel instruction-set reference, ADD/MOV/INC/DEC/Jcc/LOOP/MUL/DIV encodings.

Actual all-dialect output equality remains the responsibility of the existing
differential oracle; the pure queries added here cannot change output by themselves.

## Still planned

- Extend the encoding candidate table to additional instruction families beyond O0244's
  live cases ([O0244](O0244-microop-selection.md)) and add exact decode-boundary scheduling ([O0245](O0245-decode-width-scheduling.md)).
  O0245 already consumes `DecodeWidth` under SPEED: two slots for Pentium, three for P6,
  with conservative instruction-shape classification and a strict estimated-group improvement gate.
- A cycle-estimate battery to regression-test the numbers —
  [O0177](O0177-cycle-estimate-battery.md).
