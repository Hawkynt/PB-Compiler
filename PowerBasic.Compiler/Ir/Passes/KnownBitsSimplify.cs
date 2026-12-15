using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Folds comparisons contradicted by known bits and integer identities proven by known bits or
/// ranges (O0222, O0223, the bit half of O0218). A non-negative signed remainder by a power of two
/// also becomes an AND when it cannot be removed outright. Operand evaluation remains explicit in
/// SSA; <see cref="Dce"/> alone decides which unused producers may be discarded.
/// </summary>
public static class KnownBitsSimplify {

  public static int Run(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    return IrFunctionPassPipeline.RunStandalone(function, "knownbits", Run);
  }

  public static IrPassResult Run(IrFunction function, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(function, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));

    var known = analyses.Get(IrAnalyses.KnownBits);
    var decided = new List<(IrInstruction Instruction, IrValue Replacement)>();
    // Query the original graph: range facts include dominating comparisons and must not be
    // queried after a comparison or any of its operands has been rewritten.
    foreach (var instruction in function.AllInstructions) {
      if (instruction.Parent is null || instruction.HasNoUsers)
        continue;
      IrValue? replacement = instruction switch {
        IrCmp compare => DecideCompare(compare, known),
        IrBinary { Op: IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } binary
          => SimplifyBitwise(binary, known),
        IrBinary { Op: IrBinaryOp.SRem or IrBinaryOp.URem } rem
          => RemainderIdentity(rem, analyses.Get(IrAnalyses.Ranges), known)
            ?? (rem.Op == IrBinaryOp.SRem ? SignClearRemainder(rem, known) : null),
        _ => null,
      };
      if (replacement is not null)
        decided.Add((instruction, replacement));
    }

    if (decided.Count == 0)
      return IrPassResult.Unchanged;

    var replaced = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var (instruction, candidate) in decided) {
      var replacement = candidate;
      // A surviving operand may itself have been replaced earlier in this batch.
      while (replaced.TryGetValue(replacement, out var next))
        replacement = next;
      var block = instruction.Parent!;
      if (replacement is IrInstruction { Parent: null } fresh)
        block.InsertBefore(fresh, instruction);
      if (replacement.Type != instruction.Type) {
        var cast = new IrCast(IrCastOp.BitCast, replacement, instruction.Type);
        block.InsertBefore(cast, instruction);
        replacement = cast;
      }
      instruction.ReplaceAllUsesWith(replacement);
      instruction.EraseFromParent();
      replaced.Add(instruction, replacement);
    }

    return IrPassResult.ChangedPreservingSets(decided.Count, IrAnalysisSets.Cfg);
  }

  /// <summary><c>x = C</c> is false, and <c>x &lt;&gt; C</c> true, when some bit of <c>x</c> is known to differ from <c>C</c>'s.</summary>
  private static IrValue? DecideCompare(IrCmp compare, IrKnownBitsAnalysis known) {
    if (compare.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne) || !compare.Lhs.Type.IsInteger)
      return null;
    var (value, constant) = compare.Rhs is IrConstantInt c ? (compare.Lhs, c)
      : compare.Lhs is IrConstantInt l ? (compare.Rhs, l) : (null, null);
    if (value is null || constant is null || value is IrConstantInt)
      return null;
    var bits = known.For(value);
    var pattern = constant.ZeroExtended;
    var contradicted = (bits.Zero & pattern) != 0 || (bits.One & ~pattern & Mask(bits.Width)) != 0;
    return contradicted ? IrBuilder.ConstBool(compare.Pred == IrCmpPred.Ne) : null;
  }

  /// <summary>Bitwise identities need only independent facts about the two SSA operands.</summary>
  private static IrValue? SimplifyBitwise(IrBinary binary, IrKnownBitsAnalysis known) {
    var left = known.For(binary.Lhs);
    var right = known.For(binary.Rhs);
    if (left.Width == 0 || left.Width != right.Width)
      return null;

    var width = Mask(left.Width);
    // An AND of disjoint possible-one sets is zero, even when neither operand is a literal.
    if (binary.Op == IrBinaryOp.And && (width & ~left.Zero & ~right.Zero) == 0)
      return new IrConstantInt(binary.Type, 0);
    if (IsIdentity(binary.Op, left, right))
      return binary.Lhs;
    return IsIdentity(binary.Op, right, left) ? binary.Rhs : null;
  }

  private static bool IsIdentity(
      IrBinaryOp op, IrKnownBitsAnalysis.KnownBits value, IrKnownBitsAnalysis.KnownBits other) {
    var width = Mask(value.Width);
    return op switch {
      IrBinaryOp.And => (width & ~value.Zero & ~other.One) == 0,
      IrBinaryOp.Or => (width & ~other.Zero & ~value.One) == 0,
      IrBinaryOp.Xor => other.AreZero(width),
      _ => false,
    };
  }

  /// <summary>A remainder is its dividend when every possible dividend lies in [0, divisor).</summary>
  private static IrValue? RemainderIdentity(
      IrBinary rem, IrRangeAnalysis? ranges, IrKnownBitsAnalysis known) {
    if (!rem.Type.IsInteger || rem.Type.Bits is <= 1 or > 64 || rem.Parent is not { } block)
      return null;

    var dividend = NonNegativeRange(rem.Lhs, block, ranges, known);
    var divisor = NonNegativeRange(rem.Rhs, block, ranges, known);
    if (dividend.IsEmpty || divisor.IsEmpty || dividend.Lo < 0 || divisor.Lo <= dividend.Hi)
      return null;

    // The opcode, not the operand type, specifies signed interpretation.
    if (rem.Op == IrBinaryOp.SRem) {
      var signedMax = (long)Mask(rem.Type.Bits - 1);
      if (dividend.Hi > signedMax || divisor.Hi > signedMax)
        return null;
    }
    return rem.Lhs;
  }

  private static ValueRange NonNegativeRange(
      IrValue value, IrBasicBlock block, IrRangeAnalysis? ranges, IrKnownBitsAnalysis known) {
    var range = ranges?.RangeAt(value, block) ?? ValueRange.OfType(value.Type);
    var bits = known.For(value);
    if (bits.Width <= 0)
      return range;
    var high = Mask(bits.Width) & ~bits.Zero;
    // The interval lattice uses long endpoints. Only intersect with a bit-derived interval
    // when the sign bit is clear (signed values) and both endpoints are representable.
    if (high > long.MaxValue || (value.Type.Signed && (high & (1UL << (bits.Width - 1))) != 0))
      return range;
    return range.Meet(new ValueRange((long)bits.One, (long)high));
  }

  /// <summary>
  /// <c>x MOD 2^k</c> with x's sign bit known clear is <c>x AND (2^k - 1)</c>: a signed remainder of a
  /// non-negative dividend is the unsigned one.
  /// </summary>
  private static IrValue? SignClearRemainder(IrBinary rem, IrKnownBitsAnalysis known) {
    if (rem.Rhs is not IrConstantInt constant)
      return null;
    var bits = known.For(rem.Lhs);
    if (bits.Width <= 1 || (bits.Zero & (1UL << (bits.Width - 1))) == 0)
      return null;
    // The stored long is a bit pattern, not necessarily a positive value at the IR width.
    var divisor = constant.ZeroExtended;
    if (divisor == 0 || divisor > Mask(bits.Width - 1) || (divisor & (divisor - 1)) != 0)
      return null;
    return new IrBinary(IrBinaryOp.And, rem.Lhs, new IrConstantInt(rem.Type, (long)(divisor - 1)));
  }

  private static ulong Mask(int width) => width switch { <= 0 => 0, >= 64 => ulong.MaxValue, _ => (1UL << width) - 1 };
}
