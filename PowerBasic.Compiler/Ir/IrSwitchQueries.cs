namespace PowerBasic.Compiler.Ir;

/// <summary>
/// The two questions a back end asks an <see cref="IrSwitch"/> that are properties of the
/// instruction rather than of any target: does a case value fit the width the condition is
/// compared at, and - when the condition is a constant - which arm does control actually take.
/// </summary>
/// <remarks>
/// These are extension methods rather than members so that a selector may ask them without the
/// instruction growing target-shaped API. Should <see cref="IrSwitch"/> ever gain methods of the
/// same names, those win by the ordinary C# rule and this file becomes dead weight rather than a
/// conflict.
/// </remarks>
public static class IrSwitchQueries {

  /// <summary>The widest span a dense table covers: past it the table is mostly default entries.</summary>
  internal const int MaxDenseTableSpan = 256;

  /// <summary>How many table entries one case value may buy before the table stops being dense enough to pay.</summary>
  internal const int DenseTableDensity = 4;

  /// <summary>Whether the word dispatch selector can cover a case set with a dense address table.</summary>
  internal static bool IsDenseDispatch(int count, long span)
    => count >= DenseTableDensity && span <= MaxDenseTableSpan && span <= DenseTableDensity * (long)count;

  /// <summary>The smallest low-bit mask that separates all keys, or -1 when none fits the selector.</summary>
  internal static int FindLowBitPerfectHashWidth(IEnumerable<long> values) {
    for (var width = 3; width <= 8; ++width) {
      var mask = (1 << width) - 1;
      var used = new HashSet<long>();
      if (values.All(value => used.Add(value & mask)))
        return width;
    }
    return -1;
  }


  /// <summary>
  /// True when <paramref name="value"/> survives being truncated to the condition's storage width
  /// and read back. A switch decides by EQUALITY, which is a question about bits, so a value is
  /// representable when the low <c>Bits</c> of it - read either as signed or as unsigned - are the
  /// value itself. Anything else would compare a truncated immediate against a full-width condition
  /// and match a case the source never named.
  /// </summary>
  public static bool IsCaseValueRepresentable(this IrSwitch sw, long value) {
    var bits = sw.Condition.Type.Bits;
    if (bits is <= 0 or >= 64)
      return true;

    var mask = (1L << bits) - 1;
    var zeroExtended = value & mask;
    var sign = 1L << (bits - 1);
    var signExtended = (zeroExtended ^ sign) - sign;
    return zeroExtended == value || signExtended == value;
  }

  /// <summary>
  /// The block a condition of <paramref name="value"/> reaches: the first case naming it, or the
  /// default arm when none does. Cases are matched in source order, which is the order
  /// <see cref="IrSwitch.AddCase"/> recorded them, so a duplicated value behaves as the compare
  /// chain would.
  /// </summary>
  public static IrBasicBlock TargetFor(this IrSwitch sw, long value) {
    foreach (var (caseValue, target) in sw.Cases)
      if (caseValue == value)
        return target;

    return sw.DefaultTarget;
  }

  /// <summary>
  /// The cases as runs of neighbouring values with one target, in ascending signed order: what a back
  /// end without a table compares by, since a run is one range test however many values it has. A value
  /// named twice goes to its first case, and no run crosses from -1 to 0, so the values of each also
  /// ascend when read as unsigned.
  /// </summary>
  public static List<(long First, long Last, IrBasicBlock Target)> CaseRuns(this IrSwitch sw) {
    var unused = 64 - Math.Clamp(sw.Condition.Type.Bits, 1, 64);
    var targets = new SortedDictionary<long, IrBasicBlock>();
    foreach (var (value, target) in sw.Cases)
      targets.TryAdd(value << unused >> unused, target);
    var runs = new List<(long First, long Last, IrBasicBlock Target)>();
    foreach (var (value, target) in targets)
      if (value != 0 && runs.Count > 0 && runs[^1].Last == value - 1 && runs[^1].Target == target)
        runs[^1] = runs[^1] with { Last = value };
      else
        runs.Add((value, value, target));
    return runs;
  }
}
