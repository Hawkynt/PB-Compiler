# O0108 — Branchless select, min/max and absolute value

| | |
|---|---|
| **Status** | ✅ Implemented — target-gated INTEGER selection and P6 LONG pair selection; ABS and SGN idioms retained |
| **Stage** | x86-16 instruction selection and emission |
| **Source** | `Backend/InstructionSelector.BranchlessSelect.cs`, `Backend/InstructionSelector.cs`, `Backend/MachineEmitter.cs` |
| **Tests** | `BackendBranchlessSelectTests`, `BackendIdiomTests`, `IfConversionTests` |
| **Related** | [O0051](O0051-ir-if-conversion.md), [O0088](O0088-boolean-materialization-sbb.md), [O0174](O0174-target-cost-models.md), [C0001](C0001-386-codegen.md) |
| **Split into** | [O0248](O0248-branchless-minmax.md), [O0249](O0249-branchless-abs.md) |

## Specification

**Must:** given an INTEGER-width `IrSelect` (or a LONG result on P6+) whose arms are already available SSA values (including
constants), when optimization is enabled and the target cost model favors executing both arms,
select the same bit pattern as the original diamond without a conditional jump for the choice.
For a single-use word comparison, consume its flags directly, including the mirrored predicate
and min/max's canonical arm order. A materialized condition selects the true arm for any
nonzero value, not just BASIC's canonical -1.

**Must:** preserve faithful code generation, size-first compilation and targets without a
profitable branchless sequence. The selector must never speculate a call, load or other
potentially effectful instruction from a conditional source arm. The existing IR if-conversion
legality proof remains authoritative. No new IR operation is needed.

**Should:** reuse the same selection for word min/max and LONG results, keeping the existing
word-pair representation of LONG. Condition evaluation (including a multiword comparison) is
separate from the choice. Byte, floating-point, pointer and other unsupported result representations
retain their existing lowering. Existing ABS and SGN idioms remain unchanged.

**Could:** improve the profitability estimates with measured costs; not a prerequisite.
**Won't:** change the language, evaluate both source-level branches, or introduce a new dependency.

## Lowering

On a pipelined 486/Pentium target, a profitable word select can form a full-width mask from
`SETcc AL; NEG AL; CBW` (0/-1 in AX). Blend with
`false XOR ((true XOR false) AND mask)`, at the result width. Constant arms can precompute
their XOR. On P6 and later, initialize the destination with the false arm and use
`CMOVcc` for the true arm; a LONG pair needs two moves using the same flags.
`CMOVcc` has no immediate encoding, so stage an immediate into a register first.
Both forms require the existing `TargetCost.PreferBranchless` profitability decision;
the CPU floor is a separate legality requirement.

Reference: Intel 64 and IA-32 Architectures Software Developer's Manual, volume 2,
[SETcc and CMOVcc instruction reference](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html).
Only instruction semantics are used; implementation is original and reuses the repository assembler.

## Given / When / Then

- Given a word comparison and two constant or register arms, when a profitable target selects
  it, then the choice has no conditional branch and the signed/unsigned predicate is retained.
- Given a noncanonical nonzero condition, when selecting an integer, then it chooses the true
  arm; zero chooses the false arm.
- Given a LONG result on a profitable P6 target, when selected, then both words use the same
  condition, including values whose low and high words differ.
- Given a size objective, an early CPU, a missing cost model, or disabled optimization, when
  selected, then the original branching choice remains.
- Given effectful source arms, when the optimizer processes the diamond, then the operations
  remain conditional; no speculative evaluation is introduced.
- Given a dialect's existing ABS, SGN or min/max behavior, when optimized and faithful
  programs are compared, then output remains identical, including signed limits and ties.

## Existing idioms

The INTEGER `SGN` sequence is `cwd; neg ax; adc dx,dx; mov ax,dx`. It computes -1, 0,
or +1 even for MININT without a branch or x87 round trip. INTEGER ABS uses
`cwd; xor ax,dx; sub ax,dx`, preserving the existing MININT behavior.
The existing integer min/max recognition and canonicalization are retained.

P6 CMOV has an allocated-machine encoding test rather than execution by DOSBox; keep runtime differential
coverage on the supported SETcc targets and retain the faithful golden gate.
