namespace PowerBasic.Compiler.Asm;

public sealed partial class Assembler {

  /// <summary>O0095: share profitable branch suffixes in size-optimized standalone code.</summary>
  public bool EnableBranchTailMerge { get; set; }

  // The emitter supplies complete machine-instruction boundaries, never inferred x86 byte offsets.
  internal sealed record BranchTail(int[] Starts, int BodyEnd, int End, Label Target, bool HasJump);

  /// <summary>
  /// Cross-jump sibling blocks after their physical bytes have been emitted but before the later
  /// assembler passes. The outgoing transfer may be an explicit jump or a layout fallthrough.
  /// </summary>
  internal void MergeBranchTails(IReadOnlyList<BranchTail> tails) {
    if (!this.EnableBranchTailMerge || tails.Count < 2)
      return;

    var survivors = new List<BranchTail>();
    var cuts = new List<(int Start, int End, Label Target)>();
    // Prefer a fallthrough survivor, which already reaches the continuation without a jump.
    foreach (var tail in tails.OrderBy(t => t.HasJump)) {
      var bestStart = tail.End;
      var bestSurvivor = -1;
      foreach (var survivor in survivors) {
        if (!ReferenceEquals(tail.Target, survivor.Target))
          continue;
        var (start, shared) = this.CommonSuffix(tail, survivor);
        if (start >= bestStart || tail.End - start <= 3
            || !this.CanShareBranchTail(start, tail.End) || !this.CanShareBranchTail(shared, survivor.End))
          continue;
        bestStart = start;
        bestSurvivor = shared;
      }

      if (bestSurvivor < 0) {
        survivors.Add(tail);
        continue;
      }

      var label = this.DefineLabel();
      label.Position = bestSurvivor;
      this._boundLabels.Add(label);
      cuts.Add((bestStart, tail.End, label));
    }

    // Survivors are never themselves replaced. Their labels slide with every higher/lower cut.
    foreach (var (start, end, target) in cuts.OrderByDescending(c => c.Start))
      this.ReplaceBranchTail(start, end, target);
  }

  private (int Start, int Shared) CommonSuffix(BranchTail left, BranchTail right) {
    var a = left.BodyEnd;
    var b = right.BodyEnd;
    for (int i = left.Starts.Length - 1, j = right.Starts.Length - 1; i >= 0 && j >= 0; --i, --j) {
      var x = left.Starts[i];
      var y = right.Starts[j];
      if (a - x != b - y || !this.CongruentBranchBytes(x, y, a - x))
        break;
      a = x;
      b = y;
    }
    return (a, b);
  }

  private bool CongruentBranchBytes(int left, int right, int length) {
    var bytes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(this._buffer);
    if (!bytes.Slice(left, length).SequenceEqual(bytes.Slice(right, length)))
      return false;

    // As in O0040, matching zero placeholders alone does not establish equivalence.
    var a = this._fixups.Where(f => f.Position >= left && f.Position < left + length)
      .OrderBy(f => f.Position).Select(f => f with { Position = f.Position - left });
    var b = this._fixups.Where(f => f.Position >= right && f.Position < right + length)
      .OrderBy(f => f.Position).Select(f => f with { Position = f.Position - right });
    return a.SequenceEqual(b);
  }

  private bool CanShareBranchTail(int start, int end) {
    if (this._segmentRelocations.Any(p => p >= start && p < end))
      return false;
    // A block entry at start remains an entry (now to the replacement jump). No other
    // entry may be swallowed, including a reference made via a label plus an addend.
    if (this._boundLabels.Any(l => !l.IsConstant && l.Position > start && l.Position < end))
      return false;
    foreach (var f in this._fixups) {
      if (!f.Target.IsBound || f.Target.IsConstant)
        continue;
      var position = (long)f.Target.Position + f.Addend;
      if (position > start && position < end)
        return false;
      if (f.Position >= start && f.Position < end && position == start)
        return false;
      if (f.Addend != 0 && ((f.Target.Position < end) != (position < end)))
        return false;
    }
    return true;
  }

  private void ReplaceBranchTail(int start, int end, Label target) {
    // Drop all old records, even those in the first three bytes retained for the new JMP.
    this._fixups.RemoveAll(f => f.Position >= start && f.Position < end);
    this._peepInstrs?.RemoveAll(p => p.Start >= start && p.Start < end);
    this._schedInstrs?.RemoveAll(p => p.Start >= start && p.Start < end);
    this.RemoveBytes(start + 3, end - start - 3);
    this._buffer[start] = 0xE9;
    this._buffer[start + 1] = 0;
    this._buffer[start + 2] = 0;
    this._fixups.Add(new(start + 1, FixupKind.Rel16, target, 0));
  }
}
