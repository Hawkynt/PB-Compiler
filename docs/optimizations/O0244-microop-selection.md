# O0244 — Micro-op count selection

| | |
|---|---|
| **Status** | ✅ Implemented — target-priced selection at legal compiler-owned sites |
| **Stage** | Emitter / assembler |
| **Source** | `CodeGen/TargetCost.cs`, `Runtime/DosRuntime.Targeting.cs`, `Runtime/DosRuntime.Strings2.cs`, `Runtime/DosRuntime.ConstantInstr.cs`, `Backend/MachineEmitter.cs`, `Asm/Assembler.Instructions.cs`, `Ir/Passes/MemoryRoutineSpecialization.cs` |
| **Verified by** | `MicroOpSelectionTests`, `O0339MemoryRoutineSpecializationTests`, `TargetCostTests` |
| **Related** | [O0092](O0092-encoding-selection.md), [O0174](O0174-target-cost-models.md), [C0002](C0002-486-codegen.md) |
| **Split from** | [O0092](O0092-encoding-selection.md) |

## Specification

Select between equivalent instruction sequences by target cost, not by instruction
count. For 8086–386 and SIZE keep the compact counted branch; under SPEED on
486 and later prefer the decomposed branch when flags are dead on both edges.
The 486/Pentium entries estimate execution work (not literal decoded micro-ops);
P6 entries estimate decoded micro-ops. Numbers are relative costs, not a cycle
prediction for a particular stepping. Equal work keeps the compact branch/lookup; for frame exit, SPEED
keeps the existing separately schedulable explicit sequence.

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

The LOOP row is the rationale; the live decision is O0092's shared
`TargetCost.PreferLoopInstruction`, which compares the two forms through
`PreferEncoding` and reaches the same answer on every tier under SPEED.

### Requirements (MoSCoW)

- **Must:** keep literal inline assembly unchanged; never rewrite LOOP when
  incoming arithmetic flags may be observed on either successor. Use the existing
  label/fixup branch API. Preserve the counter's 16-bit wrapping semantics.
- **Must:** only spend additional bytes under optimization with the SPEED
  objective; all dialects and both optimizer modes must retain observable output.
- **Should:** centralize the relative cost data in TargetCost, and use it in
  compiler-owned runtime sites with local proofs of legality.
- **Should:** price frame code, register saves and short fixed copies when
  equivalent forms are available; retain the explicit form if legality is unknown.
- **Could:** extend the cost table to further encodings as their emitters expose
  legal alternatives. Decode-width scheduling is O0245.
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

## Frame, register-save and copy selection

- A word frame exit has a one-byte LEAVE alternative on 186+; the existing
  target model conservatively enables it from the 286 tier under SIZE only.
  SPEED retains explicit MOV SP,BP / POP BP: on P6 both cost three micro-ops
  but the explicit sequence permits separate scheduling. ENTER with no locals
  is four bytes versus three for PUSH BP / MOV BP,SP; with locals it is not
  generally equivalent to the SUB-based prologue (flags and register spills).
  For a nonempty frame without register spills, SIZE may select ENTER n,0
  when the existing zero-start region guarantees a subsequent independent XOR
  AX,AX before the body, making the SUB flags unobservable. Other entries
  stay explicit.
- A balanced save/restore region with no stack-relative access may use
  PUSHA/POPA under SIZE on 286+. For the six registers saved by fixed-field RSET,
  P6 PUSHA/POPA cost 18+10 micro-ops versus 6*(3+2)=30, but the compact pair
  also writes extra stack words. For a smaller live set the explicit pair costs
  less work; SPEED keeps the existing individual saves to avoid extra memory
  traffic and fixed stack layout. Do not alter regions with stack-relative
  accesses or an observable saved-SP slot.
- Short constant memory copies already use scalar load/store specialization
  ([O0242](O0242-movsd-block-copy.md), O0339). A P6 scalar copy costs three
  micro-ops (one load, two store); REP MOVS costs about six per byte for short
  counts. The existing eight-store SPEED budget corresponds to 24 scalar
  micro-ops; SIZE retains its four-store cap. Preserve the existing legality
  checks (nonvolatile, nonoverlapping, constant size and valid pointers).
  The dynamic REP MOVSB remainder is not a fixed count and stays REP.

### Additional observable behaviour

- Given a real word frame on a 286+ SIZE target, emit LEAVE, and emit
  ENTER n,0 only when nonempty, no register spills and a zero-start fill
  kills the SUB flags; for SPEED,
  an older target or the faithful path retain MOV SP,BP / POP BP. Preserve
  the return address, BP, SP and flags.
- Given fixed-field RSET with a balanced register save, select PUSHA/POPA
  only under SIZE on 286+; the copied and padded bytes stay identical.
- Given a constant P6 copy, the existing target-aware scalar specialization
  uses the micro-op budget; the first copy exceeding the budget remains a call.
- Given a filename base/extension counted loop or shell tail copy whose
  successors independently overwrite flags, use the same counted-branch
  selection as REMOVE$.

## References

- Intel, *64 and IA-32 Architectures Optimization Reference Manual*, coding rule
  31: https://cdrdv2-public.intel.com/814198/248966-Optimization-Reference-Manual-V1-049.pdf
- Michael Abrash, *Graphics Programming Black Book*, 486 instruction timing and
  address-generation interlocks, chapters 12–13:
  https://www.ngpaws.com/downloads/dosvault/abrash/80x86%20Optimizations.html
- Agner Fog, *Instruction tables*, Pentium and Pentium Pro/II/III sections (instruction tables for XLAT,
  LOOP, stack and memory instructions; pp. 182–184 in the Pentium II/III section):
  https://www.agner.org/optimize/instruction_tables.pdf

Independent implementation from timing/ISA facts; no external source code or
dependencies are incorporated.
