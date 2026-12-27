namespace PowerBasic.Compiler.Asm;

public sealed partial class Assembler {

  /// <summary>Whether a relaxation sweep met a layout it could not batch and handed over to the reference loop.</summary>
  internal bool JumpRelaxationFellBack { get; private set; }

  /// <summary>
  /// One sweep of short-jump relaxation with the same decisions and the same result as one sweep
  /// of <see cref="RunJumpRelaxationOneCutAtATime"/>, in time linear in the image.
  ///
  /// <para>
  /// The reference loop cuts each relaxed jump at once, and every cut rescans all labels, fixups and
  /// records. Here the sweep keeps every position as it was when the sweep began and answers "where
  /// is this now" from a running total of the bytes cut below it, so each jump is decided against
  /// the positions the reference would see. The sweep's cuts are applied together at its end
  /// (<see cref="RemoveBytesBatch"/>).
  /// </para>
  ///
  /// <para>
  /// That holds as long as every jump's own bytes are untouched by the other cuts and no other fixup
  /// sits in the bytes a cut removes, which the code generator always gives. Should a sweep meet
  /// anything else, it puts the image back as the sweep found it and the reference loop finishes the
  /// relaxation, so the result never depends on the shortcut.
  /// </para>
  /// </summary>
  /// <returns>Whether the sweep relaxed anything, so another sweep is needed.</returns>
  private bool RelaxJumpsOneSweep() {
    var fixups = this._fixups;
    var buffer = this._buffer;
    var count = fixups.Count;
    var size = buffer.Count;

    var bufferBefore = buffer.ToArray();
    var fixupsBefore = fixups.ToArray();

    var cutBelow = new CutTotals(size);
    var isCut = new bool[size];
    var cuts = new List<(int Start, int Length)>();
    var fixupsAt = new Dictionary<int, int>(count);
    foreach (var fixup in fixups)
      fixupsAt[fixup.Position] = fixupsAt.GetValueOrDefault(fixup.Position) + 1;

    int Now(int position) => position - cutBelow.Below(position);
    int TargetNow(Fixup fixup) => (fixup.Target.IsConstant ? fixup.Target.Position : Now(fixup.Target.Position)) + fixup.Addend;
    bool Untouched(int position) => position >= 0 && position < size && !isCut[position];
    bool HoldsNoFixup(int start, int end) {
      for (var position = start; position < end; ++position)
        if (fixupsAt.GetValueOrDefault(position) != 0)
          return false;
      return true;
    }
    void Move(int from, int to) {
      fixupsAt[from] -= 1;
      fixupsAt[to] = fixupsAt.GetValueOrDefault(to) + 1;
    }
    bool Cut(int start, int length) {
      for (var position = start; position < start + length; ++position)
        if (!Untouched(position))
          return false;
      for (var position = start; position < start + length; ++position)
        isCut[position] = true;
      cutBelow.Add(start + length, length);
      cuts.Add((start, length));
      return true;
    }

    var changed = false;
    var bail = false;
    for (var i = 0; i < count && !bail; ++i) {
      var f = fixups[i];
      if (!f.Target.IsBound || f.Target.IsExternal)
        continue;

      var at = f.Position;
      // a JMP to the very next instruction is a no-op (see the reference loop)
      if (f.Kind == FixupKind.Rel8 && Now(at) >= 1) {
        if (!Untouched(at - 1)) { bail = true; break; }
        if (buffer[at - 1] == 0xEB && TargetNow(f) == Now(at) + 1) {
          // the reference drops this fixup with its bytes, and its index loop then steps over the next one
          if (fixupsAt.GetValueOrDefault(at - 1) != 0 || fixupsAt[at] != 1 || !Cut(at - 1, 2)) { bail = true; break; }
          fixupsAt[at] = 0;
          changed = true;
          ++i;
        }
        continue;
      }
      // the 8086 long-conditional pair folding back into the one short jump it stands in for
      if (f.Kind == FixupKind.Rel16Pair && Now(at) >= 3) {
        if (!Untouched(at - 3) || !Untouched(at - 2) || !Untouched(at - 1)) { bail = true; break; }
        var pairStart = Now(at) - 3;
        var pairTarget = TargetNow(f);
        var pairEffective = pairTarget > pairStart + 2 ? pairTarget - 3 : pairTarget;
        var pairRel = pairEffective - (pairStart + 2);
        if (pairRel is >= sbyte.MinValue and <= sbyte.MaxValue) {
          Move(at, at - 2);
          if (!HoldsNoFixup(at - 1, at + 2) || !Cut(at - 1, 3)) { bail = true; break; }
          buffer[at - 3] = (byte)(0x70 | ((buffer[at - 3] & 0x0F) ^ 1));   // un-invert
          fixups[i] = new(at - 2, FixupKind.Rel8, f.Target, f.Addend);
          changed = true;
        }
        continue;
      }
      if (f.Kind != FixupKind.Rel16 || Now(at) < 1)
        continue;
      if (!Untouched(at - 1)) { bail = true; break; }
      var op = buffer[at - 1];
      var isJmp = op == 0xE9;
      var isJcc = false;
      if (!isJmp && op is >= 0x80 and <= 0x8F && Now(at) >= 2) {
        if (!Untouched(at - 2)) { bail = true; break; }
        isJcc = buffer[at - 2] == 0x0F;
      }
      if (!isJmp && !isJcc)
        continue;
      var startNow = Now(at) - (isJmp ? 1 : 2);   // instruction start
      var surplus = isJmp ? 1 : 2;                // bytes the short form saves
      var target = TargetNow(f);
      var effective = target > startNow + 2 ? target - surplus : target;   // a forward target slides with the cut
      var rel = effective - (startNow + 2);       // displacement from the SHORT encoding's end
      if (rel is < sbyte.MinValue or > sbyte.MaxValue)
        continue;
      var start = at - (isJmp ? 1 : 2);
      Move(at, start + 1);
      if (!HoldsNoFixup(start + 2, start + 2 + surplus) || !Cut(start + 2, surplus)) { bail = true; break; }
      buffer[start] = isJmp ? (byte)0xEB : (byte)(0x70 | (op & 0x0F));
      fixups[i] = new(start + 1, FixupKind.Rel8, f.Target, f.Addend);
      changed = true;
    }

    if (bail) {
      for (var position = 0; position < size; ++position)
        buffer[position] = bufferBefore[position];
      fixups.Clear();
      fixups.AddRange(fixupsBefore);
      this.JumpRelaxationFellBack = true;
      this.RelaxJumpsOneCutAtATimeToFixpoint();
      return false;
    }

    this.RemoveBytesBatch(cuts);
    return changed;
  }

  /// <summary>Bytes cut so far in a sweep, summed by the position each cut ends at (a Fenwick tree).</summary>
  private readonly struct CutTotals(int size) {
    private readonly int[] _tree = new int[size + 2];

    public void Add(int end, int length) {
      for (var i = Math.Min(end, this._tree.Length - 2) + 1; i < this._tree.Length; i += i & -i)
        this._tree[i] += length;
    }

    /// <summary>Bytes of the cuts that end at or below <paramref name="position"/>: what a position slides down by.</summary>
    public int Below(int position) {
      var sum = 0;
      for (var i = Math.Clamp(position, -1, this._tree.Length - 2) + 1; i > 0; i -= i & -i)
        sum += this._tree[i];
      return sum;
    }
  }
}
