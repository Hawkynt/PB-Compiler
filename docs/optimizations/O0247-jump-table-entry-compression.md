# O0247 — Jump-table entry compression

| | |
|---|---|
| **Status** | ✅ Implemented (SIZE byte-slot and unsigned byte-offset tables) |
| **Stage** | Emitter / assembler |
| **Source** | `Backend/InstructionSelector.Dispatch.cs` — `BuildDispatchTable`; `Backend/MachineEmitter.cs`; `Asm/Assembler.JumpTables.cs` — `RunJumpTableCompression` |
| **Gate** | `--optimize` + `$OPTIMIZE SIZE`; offsets require standalone layout |
| **Verified by** | `JumpTableRelaxationTests`, `JumpTableCompressionTests`, `BackendSwitchDispatchTests`, `SelectJumpTableTests`, `OptimizeAllDialectsTests` |
| **Related** | [O0029](O0029-select-jump-table.md), [O0101](O0101-jump-table-compression.md), [P0006](P0006-header-squeeze.md) |
| **Split from** | [O0101](O0101-jump-table-compression.md) |

## The idea

A word per target is the general case. Two cheaper encodings:

- **byte offsets** when every arm lies within 256 bytes of a base — half the
  table;
- **an index table** into a smaller address table when many cases share the
  same target, which is common for grouped CASE arms.

## Layout and cost

The ordinary word or byte-index table is emitted first. Once all targets are
bound and the ordinary assembler relaxation has finished, a standalone SIZE
image can replace a profitable candidate with a byte-offset table. Every
entry, including a default filling a hole, must be within 0..255 bytes of the
lowest target. The assembler encodes the replacement through its existing
MOV/ADD/JMP instruction methods and resolves offset fixups only after the
remaining cuts. The projected layout includes the candidate's own shrink;
other shrinkable tables are reconsidered until no further candidate fits.
A common rebase preserves target differences; independently
relocatable units keep the original encoding. The total dispatch plus data
must shrink, not just the data. SPEED keeps its word table.

## Requirements (MoSCoW)

- **Must:** preserve the existing bounds check, target order, holes/default and grouped-arm
  byte-index representation. For a plain dense word table under SIZE, use unsigned byte
  offsets from the lowest target address when the conservatively measured assembled target span is at most
  255 bytes and the complete replacement is strictly smaller.
- **Must:** retain the word table for distant targets, ties, SPEED, optimization off,
  or linkable images whose blocks can still be rearranged.
- **Should:** preserve the absolute relocations for the table address and base (COM rebasing);
  all byte differences are invariant under a uniform rebase.
- **Could:** revisit byte offsets for link-time movable fragments once their metadata
  describes such relative data.
- **Won't:** change switch formation, hash dispatch or shared range checks (O0101).

## Observable behavior

- Given a guarded dense table of more than four entries with nearby targets, when SIZE
  lays out a standalone image, then MOV BL,[BX+table]; ADD BX,base; JMP BX
  reconstructs the exact near address from a single unsigned byte per entry.
- Given a target difference of 255 or 256 bytes, when the assembler evaluates the
  layout, then 255 is representable and 256 is not; no truncation is permitted.
- Given a short table or a distant target, when SIZE assembles it, then the original
  word table remains.
- Given any selector including holes, below-range and above-range values, when
  executing optimized and unoptimized builds, then the observable output agrees.

The word dispatch occupies six bytes before its entries; the byte-offset dispatch
occupies ten. Thus the latter saves N - 4 bytes for N entries. A byte-index
table chosen by the selector is itself a candidate and is replaced only when the
whole offset form is smaller. Layout is checked
after branch relaxation and tail folding; offsets are calculated after all table
cuts. Instruction encoding follows the [Intel 8086 Family User's Manual](https://www.inf.pucrs.br/~calazans/undergrad/orgcomp_EC/mat_microproc/intel-8086_family_Users_Manual.pdf);
no external implementation code is reused.

The full requirements, behavior and reference material for the shared range
checks are in [O0101](O0101-jump-table-compression.md).
