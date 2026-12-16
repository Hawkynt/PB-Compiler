# O0113 — Loop bounds loaded once

| | |
|---|---|
| **Status** | ✅ Done (SSA snapshots, immediate limits and native scalar LONG/DWORD loop inputs; spills remain legal) |
| **Stage** | SSA preparation and x86-16 back end |
| **Source** | `Ir/IrLowering.cs`, `Ir/Passes/Mem2Reg.cs`, `Backend/InstructionSelector.cs`, `Backend/LinearScanAllocator.cs` |
| **Verified by** | `O0113LoopBoundsTests`, `OptimizerTests.Emit_GivenConstantForLimit*`, `RuntimeStepForTests` |
| **Related** | [O0028](O0028-loop-invariant-code-motion.md), [O0005](O0005-register-residency.md), [O0058](O0058-386-register-allocation.md), [O0112](O0112-countdown-loop.md), [O0131](O0131-exact-trip-count.md) |

## Specification

A BASIC `FOR` evaluates its limit and step once at entry, after assigning the
initial counter value. Neither subsequent assignments to the source variables
nor calls in the body may change the captured values. Constant bounds use
immediate operands where the counter width permits; variable bounds and steps
are ordinary loop-invariant SSA values. The register allocator, not a hard-coded
register assignment, determines which values can remain live across the loop.

### Requirements (MoSCoW)

- **Must:** preserve evaluation order, counter width and signedness, zero-trip
  behaviour, ascending and descending runtime steps, and the final counter value.
- **Must:** for a register-eligible loop, compare against the captured variable
  bound and increment by the captured step without rereading their source cells
  on the back edge. Under 386 SPEED, direct scalar LONG/DWORD inputs to a native
  recurrence or its comparison must remain whole dwords, avoiding repeated
  register-pair bridges.
- **Must:** preserve the existing 8086 and non-SPEED representations, and the
  optimizer-off path. A call, inline assembly clobber, register pressure,
  incompatible recurrence or unsupported memory access may require spilling or
  the existing pair representation; never force an unsafe register.
- **Should:** prefer an immediate for a representable constant and reuse existing
  SSA promotion, liveness, allocation and spill machinery.
- **Could:** improve further allocation preferences using target costs.
- **Won't:** change the calling convention, widen arbitrary indirect/device
  accesses, or promise register residency when the body cannot preserve it.

## Observable behaviour

Given a scalar limit and runtime step loaded before a natural loop, when the
386 SPEED selector can represent its induction recurrence natively, then the
loop uses whole-register comparisons and additions and reads each source cell
once. Given a narrow counter and available registers, when the loop is
allocated, then the captured bound and step remain registers across its
back edge. Given an unsupported target, a clobber, or an incompatible memory
access, then the ordinary pair or spill path remains available.

Given a FOR loop that changes its original bound and step variables, when it is
executed with optimization on or off, then it terminates using the original
values and leaves the same counter and observable output. The same applies to
negative steps, a zero-trip entry and nested loops.

## Applies to

```basic
DIM i%, n%, s%
n% = 1000
FOR i% = 1 TO n%
  s% = s% + i%
NEXT
```

With a register available, the limit is a register rather than a frame-cell
operand of the repeated compare. For a 386 LONG loop, the corresponding
comparison can use `CMP ESI, EDI` (register choices are illustrative).

## Implementation approach

`IrLowering.LowerFor` snapshots the limit in a private cell and keeps the runtime
step as SSA. `Mem2Reg` promotes the private limit to the value computed at entry;
`Licm` can move safe invariant computations. This is the current equivalent
of the old direct emitter's immediate-limit and SI/DI-residency paths.

For 386 SPEED, selection recognizes direct, typed scalar loads that
dominate a natural loop and feed a native induction phi, its bound comparison,
or its recurrence. Only ordinary frame or named scalar data cells qualify;
arbitrary pointer/device reads retain their existing representation. Allocation
must still respect every clobber and may spill when needed.

Reference: [LLVM loop-invariant code motion](https://llvm.org/docs/Passes.html#licm-loop-invariant-code-motion)
describes preheader placement and the register-pressure tradeoff. This change
uses the repository's existing SSA and x86 selection mechanisms, not external
implementation code.
