# O0062 — Loop rotation, IV simplification and fusion

| | |
|---|---|
| **Status** | 🟡 Partial — multi-block machine guard rotation, symbolic affine IV simplification and counted-loop IR fusion (including aligned contained ranges) are implemented; full dialect/oracle verification remains |
| **Stage** | IR middle end + x86 back end (instruction selection) |
| **Source** | `Ir/Passes/InductionVariableSimplification.cs`; `Ir/Passes/SymbolicInductionVariableSimplification.cs`; `Backend/MachineLoopRotation.cs` (run from `Backend/InstructionSelector.cs` under `$OPTIMIZE SPEED`). `Ir/Passes/LoopFusion.cs`; `Ir/Analysis/IrLoopDependenceAnalysis.cs` |
| **IR** | `loopfusion` merges proved-compatible schedules; `ivsimplify` creates profitable affine recurrences, including invariant SSA coefficients and safe width changes, immediately before `phicong` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/InductionVariableSimplificationTests.cs` — affine recurrence, modulo-width wrap, runtime coefficients/start/step, proven and unproved widening, nonlinear/cheap/phi-edge declines, and standard-pipeline checks; `PowerBasic.Compiler.Tests/Ir/LoopFusionTests.cs`; `PowerBasic.Compiler.Tests/Backend/MachineLoopRotationTests.cs` |
| **Related** | [O0028](O0028-loop-invariant-code-motion.md), [O0030](O0030-induction-variable-strength-reduction.md), [O0007](O0007-loop-unrolling.md), [O0111](O0111-redundant-induction-variables.md) |

## The idea

O0062 groups three classic loop transforms:

1. **Rotation** — a pre-test loop (`test; body; jmp test`) becomes
   `if !test goto end; do body while test`, which costs one branch per iteration
   instead of two and makes the body a single block that LICM and CSE can treat
   as straight-line.
2. **Induction-variable simplification** — derived induction variables
   (`j = 2*i + 3` inside the loop) are rewritten as their own incrementally
   updated variables, and redundant ones are coalesced.
3. **Fusion** — two adjacent loops with the same trip count over the same arrays
   merge into one, halving the loop overhead and improving locality.

## Applies to

```basic
DIM i%, a%(0 TO 99), b%(0 TO 99)
FOR i% = 0 TO 99 : a%(i%) = i% : NEXT
FOR i% = 0 TO 99 : b%(i%) = a%(i%) * 2 : NEXT
```

## Today

Two loops, 200 iterations of loop overhead, and `a%()` is walked twice.

## IR fusion

```basic
FOR i% = 0 TO 99
  a%(i%) = i%
  b%(i%) = a%(i%) * 2
NEXT
```

The IR pass `loopfusion` runs before `ivsimplify`. It fuses adjacent canonical
counted loops with equal trip counts and one straight-line body per loop (the
body can share its latch). Identical progressions share one counter; different
progressions retain independent counters. A contained, aligned subrange with
identical step and proven non-wrapping endpoints can share the larger schedule
with a guard around the smaller body. Both original final counters are preserved. Affine byte addresses are derived
by the shared dependence analysis: accesses must stay within compiler-owned
storage, and any conflicting access whose first-loop scheduled iteration is later
than its second-loop scheduled iteration rejects fusion. Equal strides are solved exactly;
unequal strides use GCD and interval disproval, then a bounded exact check.
Unknown memory, calls, scalar carries, escaping values, address-taken blocks
and unproved schedules decline.

The syntax-level version was retired with the direct emitter. The retired `OptLoopFusion` pre-pass merged
two adjacent `FOR` loops over the **same counter with identical bounds** whose
bodies are fusion-simple — only scalar or **counter-indexed**-array assignments,
no I/O, calls, control flow or non-counter subscripts. Because every array
subscript is exactly the counter, a value the first loop writes and the second
reads is the same element the fused iteration just produced, so the `b(i)=a(i)*2`
chain is legal; a run of such loops collapsed into one (three loops —
fill, derive, sum — fused, oracle byte-identical). The **only** rejected shape was a
scalar carry — the second body reading a scalar the first writes, or the first
reading one the second writes — which also drops the non-associative
shared-accumulator case.
It ran under `--optimize` only.

## IR induction-variable simplification

For a canonical counted SSA loop with

```text
i[n+1] = i[n] + step
```

an integer expression `f(i) = scale*i + offset` obeys

```text
f(i[n+1]) = f(i[n]) + scale*step
```

in the IR's fixed-width wrapping arithmetic. `InductionVariableSimplification`
uses that identity to replace profitable derived values such as `2*i+3` with a
header phi initialized once in the preheader and one constant add in the latch.
The multiply and address/value arithmetic inside the body then become dead and
are collected by the normal value passes.

The constant-coefficient fast path is intentionally proof-friendly: the counter and constants
must have the same integer width, and the expression tree may contain `add`,
`sub`, multiplication with one constant side, and a constant left shift. The
left-shift case matters in the real pipeline: `InstCombine` lowers `i*2` to
`i<<1`, while `VerifiedArithmeticLowering` lowers factors such as three into a
shift plus add before O0062 runs. Both are still exactly affine modulo the integer
width. Nonlinear expressions such as `i*i`, division/right shifts, calls,
memory-derived values and direct phi-edge users decline. A cheap `i + constant`
also stays as-is because replacing one add with another add plus extra
loop-carried state is not profitable. If the affine scale wraps to zero, the
derived value collapses to a constant instead.

The symbolic path uses shared additive-recurrence facts and dominating invariant
SSA values to compute the initial expression and delta once in the preheader.
It accepts nonconstant starts, steps and coefficients without needing a trip
count for same-width modulo arithmetic. Truncation commutes with modular
addition; sign and zero extension require constant first/delta and an exact
trip count proving that the source progression stays within the signed or
unsigned interval. Unproved widening declines. Only pure integer operations
are speculated, and direct phi-edge rewrites remain excluded. The symbolic path
rewrites complete stored or returned values, not partial arithmetic or address
trees: preserve counter-indexed GEPs for the vectorizer, native address induction
and BASIC writer, and preserve multiply-high patterns for reciprocal selection.

The pass runs immediately before O0111 `phicong`. That ordering is deliberate:
O0062 creates derived recurrences; O0111 can then coalesce recurrences that are
equal or differ only by a constant offset instead of carrying redundant phis.

## `DO` and `FOR` rotation

Under `$OPTIMIZE SPEED`, `MachineLoopRotation` runs on the selected machine code
of every function. For the simplest pre-tested loop, the header is `CMP; Jcc; JMP`, with two
predecessors and a single latch that ends in `JMP header`. The pass copies that
compare-and-branch suffix into the latch:

```asm
    ; DO WHILE i < n  /  FOR i% = 1 TO n
    <test; jump done if false>   ; header, now only the entry guard
top:
    <body>
    <test; jump top if true>     ; bottom test - no per-iteration JMP
done:
```

The latch's unconditional `jmp header` disappears. The condition is still
evaluated the **same N+1 times** — once on entry, once after each body — so any
side effect, the increment-then-test end value (QUIRK 2.28) and every trip count
are unchanged; a zero-trip loop is skipped by the header. Multi-branch compares sharing flags, acyclic single-entry compare regions,
and balanced x87 compare sequences are also eligible. The copied graph retains
all conditional targets and the original evaluation order. Opaque or unsupported
test computations and inline-assembly functions are not rotated.

## Still planned

- **The remaining loop shapes** — tests containing non-compare computations or
  externally entered/cyclic guard regions remain top-tested.
- **General IV analysis** — nonlinear and general Scalar-Evolution equivalence,
  and widening without a no-wrap proof, remain the wider
  [O0110](O0110-general-induction-variables.md) problem.
- **Fusion** — non-contained unequal schedules, additional loop-carried state,
  non-affine memory and unknown pointer provenance remain unsupported.
- **Verification** — the dialect/optimizer oracle matrix must pass before
  marking the optimization complete.


## IR fusion and extended rotation contract

### Requirements (MoSCoW)

- **Must:** fuse adjacent canonical counted SSA loops when their iteration
  schedules and all cross-body memory/value dependences are proved compatible;
  preserve both final counter values, zero-trip behaviour and SSA use lists.
  Reject unknown aliases, observable calls, potential arithmetic faults,
  externally entered blocks and reordered memory dependences.
- **Must:** retain the entry guard when rotating a machine loop and reproduce
  the complete ordered test at the latch, including multiple conditional
  branches. Never duplicate opaque assembly or unmodelled control flow.
- **Should:** accept affine byte accesses with different constant offsets or
  strides when the bounded dependence check proves that no first-loop access
  must precede an earlier second-loop iteration. Handle compatible subranges
  where the original iteration schedule can be preserved.
- **Must:** simplify profitable affine expressions with invariant runtime start,
  step and coefficients; accept truncation and proven non-wrapping extension,
  without assuming integer no-wrap.
- **Won't:** speculate about unknown pointer provenance, observable effects or
  the general symbolic Scalar Evolution domain (O0110).

### Observable behaviour (Given / When / Then)

- Given adjacent equal-trip loops that fill and consume matching array elements,
  when the optimizing IR pipeline fuses them, then one loop remains, with the
  producer before the consumer in each iteration and both final counters intact.
- Given affine byte addresses, when every conflicting pair retains its original
  order, then fusion is legal; when a consumer can read a future producer
  element or a scalar carry crosses iterations, then it declines.
- Given unequal or unproved iteration schedules, opaque effects, escaping
  intermediate values or out-of-object accesses, when fusion is considered,
  then the original CFG remains unless an explicit proof covers that case.
- Given invariant runtime start, step and scale, when IV simplification runs,
  then the initial value and delta are computed outside the loop and the derived
  value is advanced by one latch add.
- Given a widening cast, when its source progression is proved non-wrapping,
  then the widened recurrence may be carried; otherwise the cast remains.
- Given a pre-test machine loop with a sequence of compares and conditional
  branches to its body or exit, when SPEED rotation runs, then the entry test
  stays in place and the latch repeats that sequence in the same order.

The legality rules use the compiler's existing counted-loop and byte-dependence
analysis. Background references (algorithm descriptions only, no external code
adapted): [LLVM loop fusion](https://llvm.org/docs/LoopFusion.html) and
[LLVM loop terminology](https://llvm.org/docs/LoopTerminology.html).
