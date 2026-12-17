namespace PowerBasic.Compiler.Asm;

public sealed partial class Assembler {

  /// <summary>A NOP pad emitted by <see cref="AlignCode(int)"/>; the code after it must start on <see cref="Alignment"/>.</summary>
  private record struct CodeAlignmentPad(int Start, int Length, int Alignment, bool IsLoop);

  private List<CodeAlignmentPad>? _codeAlignments;

  private void RecordCodeAlignment(int start, int length, int alignment, bool isLoop)
    => (this._codeAlignments ??= []).Add(new(start, length, alignment, isLoop));

  /// <summary>Keeps every recorded pad describing its bytes after a cut of <paramref name="length"/> bytes at <paramref name="start"/>.</summary>
  private void SlideCodeAlignments(int start, int length) {
    if (this._codeAlignments is not { } pads)
      return;

    var end = start + length;
    int Slide(int position) => position <= start ? position : position >= end ? position - length : start;
    for (var i = 0; i < pads.Count; ++i) {
      var pad = pads[i];
      var padStart = Slide(pad.Start);
      pads[i] = pad with { Start = padStart, Length = Slide(pad.Start + pad.Length) - padStart };
    }
  }

  /// <summary>Keeps every recorded pad describing its bytes after <paramref name="length"/> bytes were inserted at <paramref name="start"/>.</summary>
  private void ShiftCodeAlignments(int start, int length) {
    if (this._codeAlignments is not { } pads)
      return;

    for (var i = 0; i < pads.Count; ++i)
      if (pads[i].Start >= start)
        pads[i] = pads[i] with { Start = pads[i].Start + length };
  }

  private void TrimCodeAlignments(int position) {
    if (this._codeAlignments is not { } pads)
      return;

    pads.RemoveAll(pad => pad.Start >= position);
    for (var i = 0; i < pads.Count; ++i)
      if (pads[i].Start + pads[i].Length > position)
        pads[i] = pads[i] with { Length = position - pads[i].Start };
  }

  /// <summary>
  /// Re-establishes the alignment the code generator asked for after the late passes cut bytes in
  /// front of a pad. Those passes (peephole, threading, tail merging, short-jump relaxation) slide
  /// everything behind a cut, so an entry that was aligned when its pad was emitted can end up a
  /// few bytes off. A pad that is long enough simply gives the surplus back, which only shortens
  /// spans. Otherwise it grows to the next boundary, but only where no short jump across it would
  /// leave its signed-byte range; such a pad keeps its place rather than break a resolved branch.
  /// </summary>
  private void RestoreCodeAlignment() {
    if (this._codeAlignments is not { Count: > 0 } pads)
      return;

    for (var i = 0; i < pads.Count; ++i) {
      var pad = pads[i];
      var misalignment = (pad.Start + pad.Length) % pad.Alignment;
      if (misalignment == 0)
        continue;

      if (pad.Length >= misalignment) {
        this.RemoveBytes(pad.Start, misalignment);
        this.AccountCodeAlignment(pad, -misalignment);
        continue;
      }

      var missing = pad.Alignment - misalignment;
      if (!this.CanGrowCodeAlignment(pad, missing))
        continue;

      this.GrowCodeAlignment(i, missing);
      this.AccountCodeAlignment(pad, missing);
    }
  }

  private void AccountCodeAlignment(CodeAlignmentPad pad, int delta) {
    this.CodeAlignmentPaddingBytes += delta;
    if (pad.IsLoop)
      this.LoopAlignmentPaddingBytes += delta;
  }

  // A label on the first pad byte names the code before the pad unless the pad is empty: then it may
  // be the aligned entry itself. Moving a preceding label past NOPs never changes what executes.
  private static bool MovesWithGrowth(CodeAlignmentPad pad, int position)
    => position > pad.Start || (position == pad.Start && pad.Length == 0);

  private bool CanGrowCodeAlignment(CodeAlignmentPad pad, int count) {
    foreach (var fixup in this._fixups) {
      if (fixup.Kind != FixupKind.Rel8 || !fixup.Target.IsBound || fixup.Target.IsExternal || fixup.Target.IsConstant)
        continue;

      var position = fixup.Position >= pad.Start ? fixup.Position + count : fixup.Position;
      var target = fixup.Target.Position + (MovesWithGrowth(pad, fixup.Target.Position) ? count : 0) + fixup.Addend;
      if (target - (position + 1) is < sbyte.MinValue or > sbyte.MaxValue)
        return false;
    }

    return true;
  }

  private void GrowCodeAlignment(int index, int count) {
    var pad = this._codeAlignments![index];
    var at = pad.Start;
    this._buffer.InsertRange(at, Enumerable.Repeat((byte)0x90, count));

    var labels = new HashSet<Label>(ReferenceEqualityComparer.Instance);
    foreach (var label in this._boundLabels)
      labels.Add(label);
    foreach (var label in this._namedLabels.Values)
      labels.Add(label);
    foreach (var fixup in this._fixups)
      labels.Add(fixup.Target);
    foreach (var label in labels)
      if (label.IsBound && !label.IsConstant && MovesWithGrowth(pad, label.Position))
        label.Position += count;

    for (var i = 0; i < this._fixups.Count; ++i)
      if (this._fixups[i].Position >= at)
        this._fixups[i] = this._fixups[i] with { Position = this._fixups[i].Position + count };
    for (var i = 0; i < this._segmentRelocations.Count; ++i)
      if (this._segmentRelocations[i] >= at)
        this._segmentRelocations[i] += count;
    if (this._schedInstrs is { } sched)
      for (var i = 0; i < sched.Count; ++i)
        if (sched[i].Start >= at)
          sched[i] = sched[i] with { Start = sched[i].Start + count };
    if (this._peepInstrs is { } peep)
      for (var i = 0; i < peep.Count; ++i)
        if (peep[i].Start >= at)
          peep[i] = peep[i] with { Start = peep[i].Start + count, ModrmPos = peep[i].ModrmPos + count };

    var pads = this._codeAlignments;
    for (var i = 0; i < pads.Count; ++i)
      if (i == index)
        pads[i] = pad with { Length = pad.Length + count };
      else if (pads[i].Start > at || (i > index && pads[i].Start == at))
        pads[i] = pads[i] with { Start = pads[i].Start + count };
  }
}
