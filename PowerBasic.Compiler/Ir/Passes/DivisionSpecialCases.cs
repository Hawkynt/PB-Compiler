using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0080: removes integer divisions and remainders whose result follows from value facts at
/// the use site. Runs before general strength reduction, which otherwise obscures these idioms.
/// </summary>
public static class DivisionSpecialCases {

  private enum Rewrite { Operand, Zero, Negate, Mask }

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "division-special-cases", Run);
  }

  /// <summary>Uses the shared interval and known-bits domains without changing the CFG.</summary>
  public static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));

    var facts = analyses.Get(IrAnalyses.Facts);
    var rewrites = new List<(IrBinary Binary, Rewrite Kind, long Mask)>();
    foreach (var binary in fn.AllInstructions.OfType<IrBinary>())
      if (binary.Parent is { } block && !binary.HasNoUsers
          && Decide(binary, block, facts) is { } rewrite)
        rewrites.Add((binary, rewrite.Kind, rewrite.Mask));

    // Query the original graph first. Build the replacements only after all facts have been read,
    // using the current operands so a preceding rewrite of a shared operand is respected.
    foreach (var (binary, kind, mask) in rewrites) {
      IrValue replacement = kind switch {
        Rewrite.Operand => binary.Lhs,
        Rewrite.Zero => new IrConstantInt(binary.Type, 0),
        Rewrite.Negate => binary.Parent!.InsertBefore(
          new IrBinary(IrBinaryOp.Sub, new IrConstantInt(binary.Type, 0), binary.Lhs), binary),
        Rewrite.Mask => binary.Parent!.InsertBefore(
          new IrBinary(IrBinaryOp.And, binary.Lhs, new IrConstantInt(binary.Type, mask)), binary),
        _ => throw new InvalidOperationException(),
      };
      binary.ReplaceAllUsesWith(replacement);
      binary.EraseFromParent();
    }

    return rewrites.Count == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(rewrites.Count, IrAnalysisSets.Cfg);
  }

  private static (Rewrite Kind, long Mask)? Decide(IrBinary binary, IrBasicBlock block, IrValueFacts facts) {
    if (binary.Op is not (IrBinaryOp.SDiv or IrBinaryOp.SRem or IrBinaryOp.UDiv or IrBinaryOp.URem))
      return null;

    var signed = binary.Op is IrBinaryOp.SDiv or IrBinaryOp.SRem;
    var remainder = binary.Op is IrBinaryOp.SRem or IrBinaryOp.URem;
    var type = binary.Type;
    // The interval domain speaks the declared mathematical signedness, not a reinterpretation
    // of the same bit pattern. It cannot represent the full unsigned 64-bit domain either.
    if (!type.IsInteger || type.Bits is < 2 or > 64 || type.Signed != signed
        || !binary.Lhs.Type.Equals(type) || !binary.Rhs.Type.Equals(type)
        || (!signed && type.Bits == 64))
      return null;

    var left = Range(binary.Lhs, block, facts);
    var right = Range(binary.Rhs, block, facts);
    if (left.IsEmpty || right.IsEmpty || right.Contains(0))
      return null;

    if (signed && left.Lo < 0 && facts.KnownBits(binary.Lhs).AreZero(1UL << (type.Bits - 1)))
      left = left.Meet(new ValueRange(0, long.MaxValue));
    if (left.IsEmpty)
      return null;

    if (right.Lo == right.Hi) {
      var divisor = right.Lo;
      if (divisor == 1)
        return (remainder ? Rewrite.Zero : Rewrite.Operand, 0);

      if (signed && divisor == -1) {
        // Narrow IDIV computes both quotient and remainder and may fault on MININT / -1.
        // The wide software remainder has no quotient overflow: it produces zero even there.
        var minimum = ValueRange.OfType(type).Lo;
        if ((remainder && type.Bits is 32 or 64) || !left.Contains(minimum))
          return (remainder ? Rewrite.Zero : Rewrite.Negate, 0);
        return null;
      }
    }

    // Use a wider mathematical integer so that even abs(long.MinValue) is representable.
    // The endpoint nearest zero gives the least magnitude of any possible divisor.
    var magnitude = right.Lo > 0 ? (Int128)right.Lo : -(Int128)right.Hi;
    if (left.Lo > -magnitude && left.Hi < magnitude)
      return (remainder ? Rewrite.Operand : Rewrite.Zero, 0);

    if (remainder && left.Lo >= 0 && right.Lo == right.Hi && right.Lo > 0
        && (right.Lo & (right.Lo - 1)) == 0)
      return (Rewrite.Mask, right.Lo - 1);

    return null;
  }

  private static ValueRange Range(IrValue value, IrBasicBlock block, IrValueFacts facts)
    => value is IrConstantInt constant
      ? ValueRange.Of(value.Type.Signed ? IrConstFold.Wrap(constant.Value, value.Type) : (long)constant.ZeroExtended)
      : facts.RangeAt(value, block);
}
