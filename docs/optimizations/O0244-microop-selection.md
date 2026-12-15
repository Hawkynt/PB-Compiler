# O0244 — Micro-op count selection

| | |
|---|---|
| **Status** | 🟡 Partial — compiler-owned counted branches and Horspool lookup |
| **Stage** | Emitter / assembler |
| **Source** | `CodeGen/TargetCost.cs`, `Runtime/DosRuntime.Targeting.cs`, `Runtime/DosRuntime.Strings2.cs`, `Runtime/DosRuntime.ConstantInstr.cs` |
| **Verified by** | `MicroOpSelectionTests` |
| **Related** | [O0092](O0092-encoding-selection.md), [O0174](O0174-target-cost-models.md), [C0002](C0002-486-codegen.md) |
| **Split from** | [O0092](O0092-encoding-selection.md) |

## Specification

Select between equivalent instruction sequences by target cost, not by instruction
count. For 8086–386 and SIZE keep the compact counted branch; under SPEED on
486 and later prefer the decomposed branch when flags are dead on both edges.
The 486/Pentium entries estimate execution work (not literal decoded micro-ops);
P6 entries estimate decoded micro-ops. Numbers are relative costs, not a cycle
prediction for a particular stepping. Equal costs keep the compact form.

| Equivalent sequence | 8086–386 | 486 | Pentium | P6 |
|---|---|---|---|---|
| LOOP / DEC CX + JNZ (taken, short) | compact | 6 / 4 | 5 / 2 | 11 / 2 |
| XLAT + zero AH / zero AH + copy index to DI + indexed byte MOV | compact | 5 / 4 | 5 / 4 | 3 / 3 |

The lookup's expansion is legal only with DI dead, AL containing the unsigned
index, BX the table base in DS and AX required zero-extended afterwards. Include
the index setup and a conservative address-generation stall on the in-order
cores in the estimate. On P6 XLAT itself decodes to two micro-ops, plus one for zeroing AH;
the expansion also costs three. Do not expand on a tie. The P6 LOOP
entry counts eleven decoded micro-ops versus two for DEC/JNZ.

### Requirements (MoSCoW)

- **Must:** keep literal inline assembly unchanged; never rewrite LOOP when
  incoming arithmetic flags may be observed on either successor. Use the existing
  label/fixup branch API. Preserve the counter's 16-bit wrapping semantics.
- **Must:** only spend additional bytes under optimization with the SPEED
  objective; all dialects and both optimizer modes must retain observable output.
- **Should:** centralize the relative cost data in TargetCost, and use it in
  compiler-owned runtime sites with local proofs of legality.
- **Could:** price additional candidate families as their emitters expose a legal
  choice, including frame code, register saves and short fixed copies.
- **Won't:** rewrite explicit inline assembly, estimate wall-clock time, or
  introduce a global flags or register liveness pass here.

## Observable behaviour

- Given a runtime REMOVE$ comparison loop whose taken edge next compares bytes
  and whose exit subtracts the match length, when optimized for 486+ SPEED,
  then emit DEC CX/JNZ; on an earlier target, SIZE or with optimization disabled,
  retain LOOP. Both forms return the same string, including partial matches and
  empty needles.
- Given a Horspool shift lookup with DI dead, when targeting 486 or Pentium
  SPEED, then zero-extend the byte index, copy it into DI and load from DS:BX+DI;
  on early or P6 targets or outside SPEED, retain XLAT. Match positions and
  non-matches must be identical.
- Given literal LOOP or XLAT in inline assembly, when assembling it, then keep
  the requested instruction (including LOOP's flag preservation).

## Other candidates

ENTER/LEAVE and PUSHA/POPA are not emitted as compiler-owned competing forms:
the frame and live-register saves are already explicit. PUSHA/POPA also have
stack-layout effects that cannot be removed merely from an instruction count.
Short constant memory copies already use scalar load/store specialization
([O0242](O0242-movsd-block-copy.md)); the runtime REP MOVSB tail has a dynamic
count. Do not unroll an unknown count without a separate profitability and
legality proof. These wider encoding decisions are not implemented here.

## References

- Intel, *64 and IA-32 Architectures Optimization Reference Manual*, coding rule
  31: https://cdrdv2-public.intel.com/814198/248966-Optimization-Reference-Manual-V1-049.pdf
- Michael Abrash, *Graphics Programming Black Book*, 486 instruction timing and
  address-generation interlocks, chapters 12–13:
  https://www.ngpaws.com/downloads/dosvault/abrash/80x86%20Optimizations.html
- Agner Fog, *Instruction tables*, Pentium and Pentium Pro/II/III sections (instruction tables for XLAT,
  LOOP and the simple replacement instructions):
  https://www.agner.org/optimize/instruction_tables.pdf

Independent implementation from timing/ISA facts; no external source code or
dependencies are incorporated.
