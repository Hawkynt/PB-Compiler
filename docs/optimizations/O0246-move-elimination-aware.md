# O0246 — Move-elimination-aware allocation

| | |
|---|---|
| **Status** | ✅ Done — target-aware spill-free allocation comparison |
| **Stage** | Register allocation |
| **Source** | `Backend/LinearScanAllocator.cs`, `Backend/LinearScanAllocator.MoveCost.cs`, `CodeGen/TargetCost.cs` |
| **Tests** | `O0246MoveEliminationTests`; `BackendDialectDifferentialTests` |
| **Related** | [O0085](O0085-copy-coalescing.md), [O0092](O0092-encoding-selection.md), [O0174](O0174-target-cost-models.md) |
| **Split from** | [O0092](O0092-encoding-selection.md) |

## The idea

Some cores resolve register-to-register moves in the **rename** stage, at zero
execution cost. Where that holds, a `MOV BX,AX` is nearly free and coalescing it
away ([O0085](O0085-copy-coalescing.md)) buys only code size — while on an 8086
the same move costs a real cycle and two bytes.

The allocator should therefore know whether moves are free on the target before
it trades register assignments to remove them.

O0092 now charges surviving word-register copies when choosing between legal
accumulator and copy-hinted assignments. Pentium Pro/II/III do not guarantee
zero-cost integer move elimination; a later target must explicitly model the
supported forms rather than infer the capability from register renaming.

## What it needs

- A "move elimination" flag and its conditions (which register classes, which
  forms) per target in [O0174](O0174-target-cost-models.md).
- The x86-16 counter-consideration from
  [O0072](O0072-register-reassignment.md): moving a value **out of AX** lengthens
  the encoding, so on this target the trade can be negative in both directions.

## Specification

- **Must:** preserve O0085's legality proof and unoptimized allocation. Compare only
  valid allocations of the same function; retain the existing fallback and spill budget.
- **Must:** model rename elimination as an explicit tuning capability, not a P6
  instruction-set guarantee. A distinct plain dword GPR copy qualifies on a tuned
  target; byte/word, memory, segment and width-changing copies do not.
- **Must:** account for the surviving copy's encoded bytes even when its execution
  cost is zero, and for losing accumulator short forms (full-immediate ALU/TEST
  and absolute stores in the existing x86-16 emitter).
- **Should:** choose the lower relative cost of the coalesced and original
  spill-free assignments; when the original fits but the merged candidate would
  require spilling, retain the original. Prefer the existing coalesced policy on
  ties. SIZE prices bytes alone; BALANCED adds one and SPEED two units per
  non-eliminable register copy. These are policy weights, not measured cycles.
- **Could:** expose a future source-level microarchitecture tuning option.
- **Won't:** infer tuning from a minimum CPU directive, change instruction
  availability, model vector copies or add a new allocator.

Given a legal copy that forces accumulator operations onto a non-accumulator,
when allocating with optimization, then retain it if its modeled cost is smaller
than the lost short forms. Given a cheap copy with no such trade, when allocating,
then coalesce it as before. Given a target explicitly supporting move elimination,
when a dword copy remains, then charge its bytes but no execution premium.
Given the same program in every dialect, when compiled in both optimization
modes, then execution must produce identical output.

Reference: [Intel 64 and IA-32 Architectures Optimization Reference Manual](https://cdrdv2-public.intel.com/821612/248966-Optimization-Reference-Manual-V1-050.pdf),
248966-050, §3.5.1.12 (Zero-Latency MOV Instructions), and the existing assembler
encoding rules. Intel documents the feature for Ivy Bridge, not the original
Pentium Pro/P6; the 16-bit example in the idea above is illustrative only and
does not qualify on that Intel implementation. No external code is reused.

## Implementation

`LinearScanAllocator.TryCoalesced` still uses the O0085 coalescer and the
existing liveness, fixed-register and addressing constraints. Where a copy has
been removed and there is an accumulator opportunity or explicit rename tuning,
it compares the original and coalesced spill-free sweeps using the same loop
residency preference. If the merged sweep does not fit, it first tries the
unmerged sweep before starting the existing spiller. No changes are made to
the unoptimized path.

`TargetCost.HasRegisterMoveElimination` is an explicit opt-in on a supplied
cost model; all existing CPU floors conservatively leave it off. A 32-bit
copy costs three bytes in 16-bit code (operand-size prefix and opcode/ModRM);
a byte/word copy costs two. The comparison is a relative cost, not a complete
instruction-size or latency estimator. It does not predict downstream peephole
rewrites, dynamic rename resource pressure or hardware timing.
