# O0078 — General multiply decomposition

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Emitter |
| **Source** | `Backend/ConstantMultiplyPlan.cs`, `Backend/InstructionSelector.cs`, `CodeGen/TargetCost.cs` |
| **Gate** | `$OPTIMIZE SPEED` |
| **Verified by** | `ConstantMultiplyPlanTests`, `InstructionSelectorTests`, `OptimizerTests`, `BackendDifferentialTests`, `SelfDifferentialTests`, `tests/diff/MULCONST.BAS` (all oracle dialects, both modes), `tests/diff/DIFF41.BAS` (overflow) |
| **Related** | [O0004](O0004-strength-reduction.md), [O0064](O0064-lea-fusion.md), [O0174](O0174-target-cost-models.md) |

## Contract

- **Must:** consider every constant bit pattern of the native modular byte, word
  and LONG/DWORD integer paths, not just multipliers with a small population count.
  Accept a constant on either side; evaluate the variable operand once. Preserve
  the low bits of the product, including negative multipliers and wraparound.
- **Must:** price the instructions actually selected against the target multiply;
  take a chain only when strictly cheaper under SPEED. Keep the existing
  multiply path under SIZE, balanced or disabled optimization, and on a tie.
- **Must:** preserve overflow checks, exact widened word products and promoted
  floating-point arithmetic. The QUAD x87 multiply is not a modular integer
  operation in the native emitter and is deliberately left alone. O0004 still
  owns zero, identity, negation and power-of-two IR folds.
- **Should:** choose the cheaper of binary and signed-digit shift/add/subtract
  chains, with a deterministic binary tie-break and at most one saved source.
- **Could:** refine estimates with measurements and add LEA/addition-chain
  factoring candidates; neither is required for general constant coverage.
- **Won't:** change the host C/LLVM back ends or add dependencies.

## Selection

Horner evaluation starts with the most significant digit times the operand,
then doubles the accumulator for each lower digit and adds or subtracts the
original operand when that digit is nonzero. The signed-digit candidate
replaces runs of ones with a carry and a subtraction. Both are identities
over integers and therefore also over residues modulo the result width.

For example, 341 = 256 + 64 + 16 + 4 + 1 and 31 = 32 - 1.
No population-count cutoff is needed. A baseline 32-bit accumulator uses a
word pair (SHL/RCL, ADD/ADC and SUB/SBB), pricing both instructions of each
operation. A single-width register uses the same legal one-bit shifts as
the 8086 baseline; no newer ISA is required.

The cost model conservatively charges each emitted register instruction one
`ShiftAddCycles` unit (including initialization; both halves for a pair),
against `Mul16Cycles`. This is a conservative proxy, not a measured latency:
the 8086 register SHL by one takes 2 clocks, ADD/SUB 3, and a register MOV 2;
the model charges 4 per instruction to leave room for fetch. On later tiers
it charges 2 per instruction. Using the word multiply as the comparison for
a LONG runtime multiply is intentionally conservative, not a claim that the
helper costs the same. The older population-count query is retained for API
compatibility; the new chain query does not silently reinterpret its units.

References: Robert Bernstein, [Multiplication by integer constants](https://research.ibm.com/publications/multiplication-by-integer-constants)
(algorithmic reference); Intel 8086 Family User's Manual, instruction set
reference data (register timings). The implementation is derived from the
arithmetic identities above, not copied from either source.

## Acceptance examples (Given / When / Then)

| Given | When | Then |
|---|---|---|
| Modular word multiply by 341, -341 or 32767 | SPEED on 8086 | A profitable chain replaces IMUL, with exact low bits |
| Modular word multiply by 23 or 341 | SPEED on 386 | The compact multiply remains |
| Modular LONG multiply by 341 | SPEED on 8086 | Carry-linked word operations reproduce the full low 32 bits |
| A runtime operand and either constant order | A chain is emitted | The operand is evaluated once |
| SIZE, balanced, or no cost model | Selection | The existing multiply remains |
| Checked or promoted source arithmetic | Optimization | The original overflow and promotion semantics remain |

The differential and execution fixtures compare observable output; instruction
shape tests pin the profitability decisions. Hardware timings and vintage-oracle
results require the corresponding CI/test environment.
