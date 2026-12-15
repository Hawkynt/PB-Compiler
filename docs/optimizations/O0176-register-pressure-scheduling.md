# O0176 — Register-pressure-aware scheduling and live-range splitting

| | |
|---|---|
| **Status** | ✅ Implemented (386+ SPEED pressure-aware scheduling and local call splitting) |
| **Stage** | Scheduling / register allocation |
| **Source** | `Backend/MachineScheduler.cs` (pressure-aware ready priority); `CodeGen/InlineAsmScheduler.cs` (dependency core); `Backend/LinearScanAllocator.cs`, `Backend/Spiller.cs` (call-local split and fallback) |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` + `$CPU 80386` or later |
| **Verified by** | `MachineSchedulerTests`, `BackendSpillTests`, `BackendRegisterPressureTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0175](O0175-critical-path-scheduling.md), [O0058](O0058-386-register-allocation.md), [O0087](O0087-rematerialization.md) |
| **Split into** | [O0264](O0264-live-range-splitting.md), [O0265](O0265-vector-lane-coalescing.md) |

## The idea

Scheduling and allocation pull in opposite directions: hoisting a load earlier
hides its latency but **lengthens its live range**, and a live range that
outlives the register file becomes a spill — which costs more than the latency
it saved. Three coupled decisions:

- **pressure-aware scheduling** — do not move a definition so far from its use
  that the allocator runs out of registers;
- **live-range splitting around calls** — spill or rematerialize only the part
  of a value's lifetime that crosses a call, instead of the whole range;
- **vector-lane coalescing** — assign related vector values to registers that
  minimize shuffles and moves.

## Applies to

```basic
$OPTIMIZE SPEED
DIM i%, a%(0 TO 99), b%(0 TO 99), c%(0 TO 99), s%
FOR i% = 0 TO 99
  s% = s% + a%(i%) + b%(i%) + c%(i%)      ' three loads, one accumulator, two registers
NEXT
```

## Implemented behavior

The machine allocator has six general-register slots (AX/CX/DX/BX/SI/DI,
shared with their wider views). This is not the older direct emitter's
two-register residency policy. The scheduler uses the allocator's inclusive
interval hulls to account for live-through values. If the original
memory-first schedule would create excess pressure, ready instructions that
fit take precedence; if the retry still exceeds the bound, the written order
is retained. Register classes, physical clobbers and coalescing constraints
remain the allocator's responsibility; a pressure count is not an allocation
proof.

For a single-definition value in a straight-line, single-block function,
with a clobbering call between uses and at least two uses after it, the
optimized allocation attempt may save after the last pre-call use and reload
before the first post-call use. Other clobbers, inline assembly, arguments,
mixed incompatible widths and control-flow edges are conservatively left to
the existing spiller. Rematerialization is offered first; the original
allocation policy is retried on the untouched machine function if the
optimized attempt fails. The spill cell is private and does not replace a
BASIC-visible local's storage.

General control-flow range splitting and vector-lane allocation are tracked
separately by O0264 and O0265.

## Implementation contract

- **Must:** preserve the existing dependency graph (including calls, clobbers,
  flags, memory and copy partners) and pinned terminators. On 386+ SPEED
  builds, use the allocator's six-register budget and inclusive live-interval
  hulls, including values entering or leaving the scheduling window.
- **Must:** if the usual memory-first order would exceed both the register
  budget and the written order's peak, retry list scheduling with projected
  excess pressure as the first ready-node priority. Keep memory clustering
  and source-order tie breaking among equally admissible nodes. Reject any
  retry that still exceeds that bound; the original order is always legal.
- **Must:** retain the existing scheduling policy for other targets/objectives
  and when optimization is disabled.
- **Should:** preserve register residency on either side of a call using the
  allocator's existing rematerialization and split/spill machinery; prefer a
  single store/reload for a safe local range with uses on both sides.
- **Could:** refine pressure by register class or latency/port availability
  ([O0175](O0175-critical-path-scheduling.md)).
- **Won't:** introduce vector lane allocation here; that is the separately
  tracked [O0265](O0265-vector-lane-coalescing.md). General CFG range splitting
  and exception-handler residency remain the responsibility of
  [O0264](O0264-live-range-splitting.md).

### Observable behavior

- Given a serial accumulation with more independent loads than registers,
  when scheduling for 386 SPEED, then a legal partial hoist remains possible
  without exceeding six simultaneously allocated virtual values.
- Given a value live through the scheduling window, when computing pressure,
  then its register counts even when no instruction names it.
- Given the baseline target or an optimization-disabled target, when
  scheduling, then the existing policy is retained.
- Given a local value used on both sides of a clobbering call, when allocation
  needs to split its lifetime, then it may keep one register range on each
  side rather than reload for each use.
- Given every supported dialect, when executing the same portable BASIC
  program with optimization on and off, then observable output is identical.

Reference: [LLVM Target-Independent Code Generator — Scheduling](https://llvm.org/docs/CodeGenerator.html#selectiondag-scheduling-and-formation-phase),
for the general register-pressure/latency trade-off. The implementation uses
the existing PB-Compiler scheduler and allocator, not upstream implementation code.
