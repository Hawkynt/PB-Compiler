namespace PowerBasic.Compiler.Asm;

public sealed partial class Assembler {

  /// <summary>Permit byte-offset tables only in a final, size-directed image.</summary>
  internal bool EnableJumpTableCompression { get; set; }

  private sealed record JumpTableCandidate(Label Start, Label Table, Label Addresses,
    Label[] Targets, byte[]? Slots, int Length);

  private readonly List<JumpTableCandidate> _jumpTableCandidates = [];

  /// <summary>
  /// Emits the ordinary dense table over the already-guarded BX index. Retain its target labels
  /// for the final layout decision: a slot index or a full address is always a safe fallback.
  /// </summary>
  internal void EmitDenseJumpTable(IReadOnlyList<Label> targets, IReadOnlyList<byte>? byteIndex) {
    var addresses = this.DefineLabel();
    var table = byteIndex is null ? addresses : this.DefineLabel();
    // a far segment reads its tables through CS, and the compressed form's encoding is a near one
    var start = this.EnableJumpTableCompression && !this.IsFarSegment ? this.DefineLabel() : null;
    if (start is not null)
      this.MarkLabel(start);

    // The normalized index is below 256, so BH remains zero when loading the byte slot.
    if (byteIndex is not null)
      this.Mov(Reg.BL, this.InCode(Mem.Byte(Reg.BX, table)));
    this.Shl(Reg.BX, 1);
    this.Jmp(this.InCode(Mem.Word(Reg.BX, addresses)));
    if (byteIndex is not null) {
      this.MarkLabel(table);
      this.Db([.. byteIndex]);
    }
    this.MarkLabel(addresses);
    foreach (var target in targets)
      this.Dw(target);

    if (start is not null)
      this._jumpTableCandidates.Add(new(start, table, addresses, [.. targets],
        byteIndex is null ? null : [.. byteIndex], this.Position - start.Position));
  }

  /// <summary>
  /// Shrink only after the other assembler passes, when every arm's actual address is available.
  /// Subsequent cuts can only shorten the distance between retained labels. Offsets remain fixups
  /// until the final image is materialized; writing the bytes at the time of the cut would leave
  /// stale entries if another table between the base and an arm shrinks later.
  /// </summary>
  private void RunJumpTableCompression() {
    if (!this.EnableJumpTableCompression)
      return;
    var pending = this._jumpTableCandidates.OrderByDescending(table => table.Start.Position).ToList();
    int shrunk;
    do
      shrunk = pending.RemoveAll(this.TryCompressJumpTable);
    while (shrunk != 0 && pending.Count != 0);
    this._jumpTableCandidates.Clear();
  }

  private bool TryCompressJumpTable(JumpTableCandidate candidate) {
    var start = candidate.Start.Position;
    var end = start + candidate.Length;
    var entries = candidate.Slots is { } slots
      ? slots.Select(slot => candidate.Targets[slot]).ToArray()
      : candidate.Targets;
    if (entries.Length is < 1 or > 256 || start < 0 || end > this.Position
        || entries.Any(target => !target.IsBound || target.IsConstant || target.IsExternal
          || target.Position > start && target.Position < end))
      return false;

    var baseLabel = entries.MinBy(target => target.Position)!;

    // Ask the assembler itself for the replacement's exact encoding and fixups, rather than
    // duplicating the instruction encoder. The byte table follows the unconditional near jump.
    var encoding = new Assembler();
    encoding.Mov(Reg.BL, Mem.Byte(Reg.BX, candidate.Table));
    encoding.Add(Reg.BX, Imm.OffsetOf(baseLabel));
    encoding.Jmp(Reg.BX);
    var newLength = encoding.Position + entries.Length;
    if (newLength >= candidate.Length)
      return false;
    var removed = candidate.Length - newLength;
    int ProjectedPosition(Label label) => label.Position >= end ? label.Position - removed : label.Position;
    if (entries.Max(ProjectedPosition) - ProjectedPosition(baseLabel) > byte.MaxValue
        || !this.HasOriginalTableFixups(candidate, start, end))
      return false;

    // Remove the old address references, then slide every downstream label/relocation through
    // the same mechanism as short-jump relaxation. No pass that reads instruction records runs
    // after this replacement.
    this._fixups.RemoveAll(fixup => fixup.Position >= start && fixup.Position < end);
    if (!ReferenceEquals(candidate.Table, candidate.Addresses))
      this._boundLabels.Remove(candidate.Addresses);
    this.RemoveBytes(start + newLength, removed);
    candidate.Table.Position = start + encoding.Position;

    for (var i = 0; i < encoding.Position; ++i)
      this._buffer[start + i] = encoding._buffer[i];
    this._fixups.AddRange(encoding._fixups.Select(fixup => fixup with { Position = start + fixup.Position }));
    for (var i = 0; i < entries.Length; ++i) {
      var position = candidate.Table.Position + i;
      this._buffer[position] = 0;
      this._fixups.Add(new(position, FixupKind.Offset8, entries[i], 0, baseLabel));
    }
    return true;
  }

  // A preceding tail merge can delete a candidate. Require its original internal references
  // to still be present, and decline if another instruction references its interior.
  private bool HasOriginalTableFixups(JumpTableCandidate candidate, int start, int end) {
    var tableStart = candidate.Table.Position;
    var addressStart = candidate.Addresses.Position;
    var slotCount = candidate.Slots?.Length ?? 0;
    var instructionBytes = candidate.Slots is null ? 6 : 10;
    if (tableStart != start + instructionBytes || addressStart != tableStart + slotCount
        || end != addressStart + 2 * candidate.Targets.Length)
      return false;

    var actual = this._fixups.Where(fixup => fixup.Position >= start && fixup.Position < end).ToHashSet();
    if (actual.Count != candidate.Targets.Length + (candidate.Slots is null ? 1 : 2)
        || !actual.Contains(new(tableStart - 2, FixupKind.Abs16, candidate.Addresses, 0)))
      return false;
    if (candidate.Slots is not null && !actual.Contains(new(start + 2, FixupKind.Abs16, candidate.Table, 0)))
      return false;
    for (var i = 0; i < candidate.Targets.Length; ++i)
      if (!actual.Contains(new(addressStart + 2 * i, FixupKind.Abs16, candidate.Targets[i], 0)))
        return false;

    return !this._fixups.Any(fixup => (fixup.Position < start || fixup.Position >= end)
      && fixup.Target.IsBound && !fixup.Target.IsConstant
      && fixup.Target.Position + fixup.Addend > start && fixup.Target.Position + fixup.Addend < end);
  }
}
