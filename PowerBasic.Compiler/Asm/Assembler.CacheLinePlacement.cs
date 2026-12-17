namespace PowerBasic.Compiler.Asm;

public sealed partial class Assembler {
  private const int _MAX_ENTRY_PADDING = 3;
  private const int _MAX_IMAGE_PADDING = 32;
  private readonly List<(Label Start, Label End)> _cacheLineEntries = [];
  private bool _cacheLinePlacementRan;

  internal int CacheLineBoundary { get; set; }
  internal int CacheLinePaddingBytes { get; private set; }

  // The end marker also prevents the scheduler from moving an unrelated instruction into the entry bundle.
  internal void TrackCacheLineEntry(Label start, Label end) {
    if (this.CacheLineBoundary == 0)
      return;
    if (!end.IsBound)
      this.MarkLabel(end);
    this._cacheLineEntries.Add((start, end));
  }

  private void RunCacheLinePlacement() {
    if (this._cacheLinePlacementRan || this.CacheLineBoundary == 0)
      return;
    this._cacheLinePlacementRan = true;
    var boundary = this.CacheLineBoundary;
    var labels = new HashSet<Label>(this._boundLabels, ReferenceEqualityComparer.Instance);
    labels.UnionWith(this._namedLabels.Values);
    labels.UnionWith(this._fixups.Select(fixup => fixup.Target));

    foreach (var (start, end) in this._cacheLineEntries.OrderBy(entry => entry.Start.Position).ToArray()) {
      var offset = start.Position;
      var length = end.Position - offset;
      if (length <= 0 || length > boundary || offset < 0 || end.Position > this.Position)
        continue;
      var remaining = boundary - offset % boundary;
      if (length <= remaining || remaining > _MAX_ENTRY_PADDING
          || this.CacheLinePaddingBytes + remaining > _MAX_IMAGE_PADDING)
        continue;
      if (this.Position + remaining > 0x10000
          || labels.Any(label => label.IsBound && !label.IsConstant && label.Position > 0x10000 - remaining)
          || !this.CanInsertCacheLinePadding(offset, remaining))
        continue;

      this._buffer.InsertRange(offset, Enumerable.Repeat((byte)0x90, remaining));
      foreach (var label in labels)
        if (label.IsBound && !label.IsConstant && label.Position >= offset)
          label.Position += remaining;
      for (var i = 0; i < this._fixups.Count; ++i)
        if (this._fixups[i].Position >= offset)
          this._fixups[i] = this._fixups[i] with { Position = this._fixups[i].Position + remaining };
      for (var i = 0; i < this._segmentRelocations.Count; ++i)
        if (this._segmentRelocations[i] >= offset)
          this._segmentRelocations[i] += remaining;
      this.ShiftCodeAlignments(offset, remaining);
      this.CacheLinePaddingBytes += remaining;
      this.CodeAlignmentPaddingBytes += remaining;
    }
  }

  private bool CanInsertCacheLinePadding(int offset, int padding) {
    foreach (var relocation in this._segmentRelocations)
      if (relocation < offset && relocation + 2 > offset)
        return false;
    foreach (var fixup in this._fixups) {
      var width = fixup.Kind == FixupKind.Rel8 ? 1 : 2;
      if (fixup.Position < offset && fixup.Position + width > offset)
        return false;
      if (!fixup.Target.IsBound || fixup.Target.IsConstant)
        continue;
      var target = fixup.Target.Position + fixup.Addend;
      var movesTarget = fixup.Target.Position >= offset;
      // The addend refers to the same byte only if both its base and effective address move together.
      if (movesTarget != (target >= offset))
        return false;
      if (fixup.Kind != FixupKind.Rel8)
        continue;
      var displacement = target + (movesTarget ? padding : 0)
        - (fixup.Position + (fixup.Position >= offset ? padding : 0) + 1);
      if (displacement is < sbyte.MinValue or > sbyte.MaxValue)
        return false;
    }
    return true;
  }
}
