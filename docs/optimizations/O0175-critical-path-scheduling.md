# O0175 — Latency- and port-aware scheduling

| | |
|---|---|
| **Status** | ✅ Implemented (target-costed list scheduling; existing dependency and pressure constraints) |
| **Stage** | Assembler scheduling and x86 machine scheduling |
| **Source** | `CodeGen/TargetCost.cs`, `CodeGen/InlineAsmScheduler.cs`, `Asm/Assembler.Schedule.cs`, `Backend/MachineScheduler.cs` |
| **Gate** | Existing scheduling gates; target-aware ordering under SPEED |
| **Verified by** | `O0175SchedulingTests`, `AssemblerScheduleTests`, `MachineSchedulerTests`, `BackendDialectDifferentialTests`; differential oracle gate |
| **Related** | [O0038](O0038-instruction-scheduling.md), [O0174](O0174-target-cost-models.md), [O0176](O0176-register-pressure-scheduling.md) |

## Implemented behavior and specification

[O0038](O0038-instruction-scheduling.md) constructs a conservative dependency
DAG. O0175 changes the selection among ready instructions, not that DAG.

### Requirements (MoSCoW)

- **Must:** compute each instruction's latency-weighted remaining critical path
  (its latency plus the maximum successor path, or its latency for a leaf).
- **Must:** track earliest issue cycles from dependencies and target execution
  resource availability. Choose the earliest feasible candidate, then the
  longest remaining path, then original instruction index. Reserve the
  selected resource and address-generation capacity before selecting again.
  When alternative execution resources are equally available, prefer the
  secondary integer resource so the primary remains free for constrained work.
- **Must:** supply representative per-tier latencies and execution resources
  from `TargetCost`: early single integer execution and memory bus, Pentium
  U/V-style integer resources, and P6 integer and memory resources. Charge
  memory references for address generation and distinguish read-modify-write
  from a single access; recognize address-only, multiply and x87 operations
  where the existing descriptor identifies them.
- **Must:** preserve every existing dependency and barrier, the exact encoded
  instruction blocks, existing optimizer gates and machine register-pressure
  veto. No change to SIZE or optimizer-off policy.
- **Should:** preserve the legacy ordering for callers that do not supply a
  SPEED cost model; use the compilation target for production scheduling.
- **Could:** refine representative latencies and port classes using the
  cycle-estimate battery ([O0177](O0177-cycle-estimate-battery.md)).
- **Won't:** re-encode instructions, introduce address temporaries, speculate
  across potentially aliasing stores, or add runtime guards in this pass.
  Those require separate legality machinery ([O0092](O0092-encoding-selection.md),
  [O0173](O0173-speculative-load-hoisting.md), [O0176](O0176-register-pressure-scheduling.md)).
  Address-generation pressure here means scheduling existing address work,
  not synthesizing new instructions.

### Observable behavior

- Given independent ready instructions with different remaining paths,
  when their resources are equally available, then the deeper weighted
  path issues first even if it appeared later in the input.
- Given equally deep independent instructions that compete for a memory
  resource, when another resource can issue sooner, then independent work
  uses it rather than waiting for the busy resource.
- Given a target change, when the same window is scheduled, then the
  model's differing latency/resource constraints may change its order.
- Given register, flags, memory or stack dependencies, labels, fixups
  or unknown instructions, when scheduling runs, then all existing
  ordering constraints and window boundaries are respected.
- Given no SPEED cost model or scheduling disabled, then the existing
  behavior is retained.
- Given the same legal program in each dialect and optimizer mode, when
  executed against the oracle, then observable output is byte-identical.

## Model limits and references

The model is deliberately an estimate, not a cycle simulator. It does not
claim exact instruction pairing, cache timing, micro-op decoding or a
measured speedup. It emits no NOPs and changes no instruction encoding.
The dependency graph remains conservative, including anti/output dependencies.

Reference concepts: [Agner Fog, The microarchitecture of Intel, AMD and VIA CPUs](https://www.agner.org/optimize/microarchitecture.pdf)
(Pentium and P6 pipeline descriptions), [LLVM machine scheduler documentation](https://llvm.org/doxygen/MachineScheduler_8h_source.html)
(critical paths and processor resources). The implementation extends the
repository's existing scheduler independently; no external implementation
code or dependencies are incorporated.
