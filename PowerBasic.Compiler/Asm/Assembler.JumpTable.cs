namespace PowerBasic.Compiler.Asm;

public sealed partial class Assembler {

  /// <summary>O0247: permit byte-offset tables in standalone SIZE images.</summary>
  internal bool EnableJumpTableRelaxation { get; set; }

  private readonly List<(Label Table, IReadOnlyList<Label> Targets)> _jumpTables = [];

  /// <summary>Emits a word table for a guarded zero-based BX index (at most 256 entries).</summary>
  internal void EmitDenseJumpTable(IReadOnlyList<Label> targets) {
    var table = this.DefineLabel();
    this.Shl(Reg.BX, 1);
    this.Jmp(Mem.Word(Reg.BX, table));
    this.MarkLabel(table);
    foreach (var target in targets)
      this.Dw(target);
    if (this.EnableJumpTableRelaxation && targets.Count is > 4 and <= 256)
      this._jumpTables.Add((table, targets));
  }

  /// <summary>
  /// Runs after all other layout cuts. The ordinary word table costs 6 + 2N bytes;
  /// the offset form costs 10 + N. Keep the original unless the complete replacement
  /// saves space and all target differences fit an unsigned byte.
  /// </summary>
  private void RunJumpTableRelaxation() {
    var compressed = new List<(Label Table, Label Base, IReadOnlyList<Label> Targets)>();
    foreach (var (table, targets) in this._jumpTables) {
      // Tail folding or truncation can have removed the dispatch. Its original fixup
      // identifies the surviving table by label identity, not by an opcode scan.
      var start = table.Position - 6;
      if (start < 0 || !this._fixups.Any(f => f.Position == start + 4
          && f.Kind == FixupKind.Abs16 && ReferenceEquals(f.Target, table)))
        continue;

      var end = table.Position + 2 * targets.Count;
      if (targets.Any(target => !target.IsBound || target.IsConstant || target.IsExternal
          || (target.Position > start && target.Position < end)))
        continue;

      var baseLabel = targets.MinBy(target => target.Position)!;
      if (targets.Max(target => target.Position) - baseLabel.Position > byte.MaxValue)
        continue;

      // Intel 8086: MOV BL,[BX+disp16]; ADD BX,imm16; JMP BX.
      // The guard established BH=0 before the dispatch. The two absolute words
      // remain ordinary fixups so COM rebasing adjusts both, never the byte entries.
      byte[] dispatch = [0x8A, 0x9F, 0, 0, 0x81, 0xC3, 0, 0, 0xFF, 0xE3];
      this._fixups.RemoveAll(f => f.Position >= start && f.Position < end);
      this.RemoveBytes(start + dispatch.Length + targets.Count, targets.Count - 4);
      for (var i = 0; i < dispatch.Length; ++i)
        this._buffer[start + i] = dispatch[i];
      table.Position = start + dispatch.Length;
      this._fixups.Add(new(start + 2, FixupKind.Abs16, table, 0));
      this._fixups.Add(new(start + 6, FixupKind.Abs16, baseLabel, 0));
      compressed.Add((table, baseLabel, targets));
    }

    // A later table cut may shorten the distance between two earlier targets.
    // Reconstruct every byte from the final labels, not the pre-cut addresses.
    foreach (var (table, baseLabel, targets) in compressed)
      for (var i = 0; i < targets.Count; ++i)
        this._buffer[table.Position + i] = checked((byte)(targets[i].Position - baseLabel.Position));

    this._jumpTables.Clear();
  }
}
