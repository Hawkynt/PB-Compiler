# O0312 — Parallel reduction

| | |
|---|---|
| **Status** | ✅ Implemented — hosted C/LLVM opt-in, conservative single-reduction slice |
| **Stage** | Mid-end |
| **IR** | `Ir/Passes/ParallelReduction.cs`, `Ir/Passes/ParallelLoopVersioning.cs`, `runtime/pbc_parallel.c` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/ParallelReductionTests.cs`, `PowerBasic.Compiler.Tests/Ir/CBackendTests.cs` |
| **Related** | [O0119](O0119-reduction-recognition.md), [O0120](O0120-multiple-accumulators.md), [O0311](O0311-parallel-loop-versioning.md), [O0317](O0317-false-sharing-avoidance.md) |

## The idea

A reduction is the one common loop-carried dependence that does not necessarily make a loop serial.
Instead of sharing one accumulator, each worker starts from the operator's identity, folds its own
slice, and the partial results are combined after the workers finish. Integer addition and
multiplication are associative modulo the IR width, as are `AND`, `OR` and `XOR`, so regrouping those
operations preserves the result exactly.

```basic
DIM i%, s&, a&(0 TO 999999)
FOR i% = 0 TO 999999
  s& = s& + a&(i%)
NEXT
```

## Implemented middle-end contract

`ParallelReduction.Analyze` recognizes the SSA shape
`phi(init, op(phi, input))` (including the commuted operand order) inside the repository's proven
single-backedge counted-loop shape. It returns an `IrParallelReduction` descriptor containing the
accumulator, update, per-iteration input, original initial value, operator identity, loop boundaries
and exact trip count.

The supported operators are integer `add`, `mul`, `and`, `or` and `xor`. The identities are `0`, `1`,
all-one bits, `0` and `0` respectively. The analysis declines when:

- the candidate is the induction variable rather than a reduction;
- the update is floating-point or uses a non-associative operator such as subtraction, division,
  remainder or shifts;
- the running accumulator is read by anything else inside the loop;
- the update result itself is observed inside the loop; or
- the nominal per-iteration input depends, directly or transitively, on the accumulator.

The last three checks are essential. A syntactic `acc = acc + x` is not privatizable if another
statement observes `acc`, or if `x` is actually derived from `acc` through another instruction.

## Hosted lowering contract

**Must:** given an O0311-eligible straight-line counted loop with one recognized
integer reduction (8, 16, 32 or 64 bits), at least 1024 trips and no other
loop-carried SSA value except its induction counter, the hosted opt-in pass
retains the original loop and creates a guarded parallel path. Pure and
read-only reductions do not need a memory write to qualify. Any memory writes
must still pass O0172's complete independence proof. The update must have no
users except its accumulator; only the final accumulator may escape. The exit
must have no other predecessor or existing phi, and the original induction
counter must not escape.

The outlined callback returns the input's zero-extended bit pattern as a
64-bit unsigned value; for an already 64-bit input its bits are unchanged.
The operator-specific variadic runtime entry receives the first counter,
step, trip count, original initial value and callback. It folds the inputs
using OpenMP's unsigned reduction clauses (private identity-initialized
accumulators, combined after the workers finish). The original initial value
is applied once. Truncating to the original width preserves modulo arithmetic
for addition and multiplication and the exact bitwise result for AND/OR/XOR.
An exit phi joins the sequential accumulator with the parallel result.

**Must:** given an unsupported reduction, escaped running value, additional
loop-carried phi, unprovable memory independence, unsupported capture, small
trip count or unsupported control-flow shape, leave the loop sequential.
The O0311 host/opt-in policy and no-OpenMP fallback remain unchanged.

**Should:** verify the IR, emit C and LLVM, and compare executed hosted C
against the original sequential IR for every supported operator, including
nonzero initial values and wraparound.

**Could:** support multiple simultaneous reductions and generalized exit
merges in a later extension.

**Won't:** enable native DOS threads, floating-point reassociation, or
introduce a new dependency. The existing OpenMP runtime owns worker-private
storage and combination; no shared per-iteration accumulator is introduced,
which is why [O0317](O0317-false-sharing-avoidance.md) needs no padded slots here.

## Reference model

The behavioral model follows the OpenMP reduction contract: each participating execution context gets
a private reduction copy initialized from an operator-specific identity and the private results are
combined at the end. The implementation here is original and uses the specification only as a
behavioral reference; no external implementation code or dependency is used.

- [OpenMP 5.2 — reduction clauses](https://www.openmp.org/spec-html/5.2/openmpsu52.html)
