namespace PowerBasic.Compiler.CodeGen;

/// <summary>Conservative decoder placement over already legal instruction schedules (O0245).</summary>
internal sealed class DecodePlacement(
    TargetCost cost, DecodePlacement.Shape[] shapes, Func<int, int, bool> conflicts) {
  internal enum Shape { Solo, Primary, Simple }

  private int _remaining;
  private int _previous = -1;
  private int _groups;

  // Use only known unprefixed forms. Intel's P6 template has one complex decoder and two
  // simple ones; on Pentium we conservatively pair a memory operation only with a register op.
  // Unknown instructions occupy an entire estimated group, not an invented number of micro-ops.
  internal static Shape Classify(TargetCost cost, byte opcode, int length, bool memRead, bool memWrite) {
    if (length is < 1 or > 7)
      return Shape.Solo;
    var isMove = opcode is >= 0x88 and <= 0x8B or >= 0xA0 and <= 0xA3 or >= 0xB0 and <= 0xBF;
    var isAlu = (opcode <= 0x3B && opcode is not (>= 0x10 and <= 0x1B) && (opcode & 7) <= 3)
      || opcode is 0x84 or 0x85;
    if (!isMove && !isAlu)
      return Shape.Solo;
    if (!memRead && !memWrite)
      return Shape.Simple;
    if (cost.Tier == CpuTier.Pentium)
      return isMove ? Shape.Primary : Shape.Solo;
    return isMove && !memWrite ? Shape.Simple : Shape.Primary;
  }

  internal static int[]? PreferSchedule(TargetCost cost, Shape[] shapes, Func<int, int, bool> conflicts,
      Func<int, bool> touchesMemory, int[]? baseline) {
    var placement = new DecodePlacement(cost, shapes, conflicts);
    var candidate = InlineAsmScheduler.ScheduleByDependency(shapes.Length, conflicts, touchesMemory,
      index => -placement.Priority(index), placement.Place);
    if (candidate == null && baseline == null)
      return null;

    var original = new DecodePlacement(cost, shapes, conflicts);
    for (var i = 0; i < shapes.Length; ++i)
      original.Place(baseline == null ? i : baseline[i]);

    // Ties preserve the existing memory-first policy. This is a relative group estimate,
    // not a cycle prediction (alignment, execution latency and prefix penalties are not modelled).
    return placement._groups < original._groups ? candidate : baseline;
  }

  private bool CanAppend(int index) => this._remaining > 0 && shapes[index] == Shape.Simple
    && (cost.Tier != CpuTier.Pentium
        || !conflicts(Math.Min(this._previous, index), Math.Max(this._previous, index)));

  private int Priority(int index) => this.CanAppend(index) ? 2 : shapes[index] switch {
    Shape.Primary => 1,
    Shape.Simple => 0,
    _ => -1,
  };

  private void Place(int index) {
    if (this.CanAppend(index))
      --this._remaining;
    else {
      ++this._groups;
      this._remaining = shapes[index] == Shape.Solo ? 0 : cost.DecodeWidth - 1;
    }
    this._previous = index;
  }
}
