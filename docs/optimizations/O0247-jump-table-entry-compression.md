# O0247 — Jump-table entry compression

| | |
|---|---|
| **Status** | ✅ Implemented (SIZE byte-slot and unsigned byte-offset tables) |
| **Stage** | Emitter |
| **Source** | `Backend/InstructionSelector.Dispatch.cs` — `BuildDispatchTable`; `Asm/Assembler.JumpTables.cs` — `RunJumpTableCompression` |
| **Gate** | `$OPTIMIZE SIZE` |
| **Verified by** | `JumpTableCompressionTests`, `BackendSwitchDispatchTests`, `SelectJumpTableTests` |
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

The full requirements, behavior and reference material are in
[O0101](O0101-jump-table-compression.md).
