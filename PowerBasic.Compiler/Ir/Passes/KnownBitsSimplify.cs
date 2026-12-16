using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Folds comparisons contradicted by known bits and integer identities proven by known bits or
/// ranges (O0222, O0223, the bit half of O0218): a comparison with a constant that a known bit
/// contradicts, an AND whose mask selects only known bits (<c>(n * 4) AND 3</c> is 0) or every bit
/// that could be one (<c>(n AND 7) AND 15</c> is <c>n AND 7</c>), AND/OR/XOR whose other operand is
/// neutral by its known bits, and a remainder whose dividend already lies below its divisor. A
/// non-negative signed remainder by a power of two also becomes an AND when it cannot be removed
/// outright. The facts come from the reduced product in <see cref="IrValueFacts"/>; general comparison
/// folding is <see cref="RangeCheckElim"/>'s. Operand evaluation remains explicit in SSA;
/// <see cref="Dce"/> alone decides which unused producers may be discarded.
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

    var facts = analyses.Get(IrAnalyses.Facts);
    var replacements = new Dictionary<IrInstruction, IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var instruction in function.AllInstructions) {
      if (instruction.Parent is not { } block || instruction.HasNoUsers)
        continue;
      IrValue? replacement = instruction switch {
        IrCast cast => CollapseExtension(cast, facts, block),
        IrCmp compare => DecideCompare(compare, facts, block),
        IrBinary { Op: IrBinaryOp.And } and => SimplifyAnd(and, facts, block) ?? SimplifyBitwise(and, facts, block),
        IrBinary { Op: IrBinaryOp.Or or IrBinaryOp.Xor } binary => SimplifyBitwise(binary, facts, block),
        IrBinary { Op: IrBinaryOp.SRem or IrBinaryOp.URem } rem
          => RemainderIdentity(rem, facts, block)
            ?? (rem.Op == IrBinaryOp.SRem ? SignClearRemainder(rem, facts, block) : null),
        _ => null,
      };
      if (replacement is null)
        continue;
      // A surviving operand may differ from the result in signedness only; keep the result type.
      if (replacement.Type != instruction.Type)
        replacement = new IrCast(IrCastOp.BitCast, replacement, instruction.Type);
      replacements.Add(instruction, replacement);
    }

    // Query a stable SSA snapshot. Insert new definitions at their own anchors before resolving
    // aliases, so a replacement never ends up defined at a later use in a different block.
    foreach (var (instruction, replacement) in replacements)
      if (replacement is IrInstruction { Parent: null } fresh)
        instruction.Parent!.InsertBefore(fresh, instruction);
    foreach (var (instruction, candidate) in replacements) {
      var replacement = candidate;
      while (replacement is IrInstruction old && replacements.TryGetValue(old, out var next))
        replacement = next;
      instruction.ReplaceAllUsesWith(replacement);
      instruction.EraseFromParent();
    }
    return replacements.Count == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(replacements.Count, IrAnalysisSets.Cfg);
  }

  /// <summary>Extending a truncation is an identity only if the discarded bits already match the extension.</summary>
  private static IrValue? CollapseExtension(IrCast cast, IrValueFacts facts, IrBasicBlock block) {
    if (cast.Op is not (IrCastOp.ZExt or IrCastOp.SExt)
        || cast.Value is not IrCast { Op: IrCastOp.Trunc } trunc
        || !cast.Type.IsInteger || !trunc.Type.IsInteger || !cast.Type.SameStorage(trunc.Value.Type)
        || trunc.Type.Bits <= 0 || trunc.Type.Bits >= cast.Type.Bits || cast.Type.Bits > 64)
      return null;

    var bits = facts.KnownBitsAt(trunc.Value, block);
    var high = Mask(cast.Type.Bits) & ~Mask(trunc.Type.Bits);
    if (cast.Op == IrCastOp.ZExt)
      return bits.AreZero(high) ? trunc.Value : null;

    // Include the retained sign bit: known upper ones with an unknown sign are not enough.
    var signAndHigh = high | (1UL << (trunc.Type.Bits - 1));
    return bits.AreZero(signAndHigh) || bits.AreOne(signAndHigh) ? trunc.Value : null;
  }

  /// <summary><c>x = C</c> is false, and <c>x &lt;&gt; C</c> true, when some bit of <c>x</c> is known to differ from <c>C</c>'s.</summary>
  private static IrValue? DecideCompare(IrCmp compare, IrValueFacts facts, IrBasicBlock block) {
    if (compare.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne) || !compare.Lhs.Type.IsInteger)
      return null;
    var (value, constant) = compare.Rhs is IrConstantInt c ? (compare.Lhs, c)
      : compare.Lhs is IrConstantInt l ? (compare.Rhs, l) : (null, null);
    if (value is null || constant is null || value is IrConstantInt)
      return null;
    var bits = facts.KnownBitsAt(value, block);
    var pattern = constant.ZeroExtended;
    var contradicted = (bits.Zero & pattern) != 0 || (bits.One & ~pattern & Mask(bits.Width)) != 0;
    return contradicted ? IrBuilder.ConstBool(compare.Pred == IrCmpPred.Ne) : null;
  }

  /// <summary><c>x AND M</c>: constant when M selects only known bits of x, x when M keeps every bit x could have set.</summary>
  private static IrValue? SimplifyAnd(IrBinary and, IrValueFacts facts, IrBasicBlock block) {
    var (value, mask) = and.Rhs is IrConstantInt m ? (and.Lhs, m)
      : and.Lhs is IrConstantInt n ? (and.Rhs, n) : (null, null);
    if (value is null || mask is null || value is IrConstantInt)
      return null;
    var bits = facts.KnownBitsAt(value, block);
    var width = Mask(bits.Width);
    var selected = mask.ZeroExtended & width;
    if (bits.Width == 0)
      return null;
    if ((selected & ~(bits.Zero | bits.One)) == 0) {
      var pattern = unchecked((long)(selected & bits.One));
      return new IrConstantInt(and.Type, and.Type.IsBool ? pattern : IrConstFold.Wrap(pattern, and.Type));
    }
    var possiblyOne = width & ~bits.Zero;
    return (possiblyOne & ~selected) == 0 ? value : null;
  }

  /// <summary>Bitwise identities need only independent facts about the two SSA operands.</summary>
  private static IrValue? SimplifyBitwise(IrBinary binary, IrValueFacts facts, IrBasicBlock block) {
    var left = facts.KnownBitsAt(binary.Lhs, block);
    var right = facts.KnownBitsAt(binary.Rhs, block);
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
  private static IrValue? RemainderIdentity(IrBinary rem, IrValueFacts facts, IrBasicBlock block) {
    if (!rem.Type.IsInteger || rem.Type.Bits is <= 1 or > 64)
      return null;

    // The reduced product already meets each interval with the bounds its known bits imply.
    var dividend = facts.RangeAt(rem.Lhs, block);
    var divisor = facts.RangeAt(rem.Rhs, block);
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

  /// <summary>
  /// <c>x MOD 2^k</c> with x's sign bit known clear is <c>x AND (2^k - 1)</c>: a signed remainder of a
  /// non-negative dividend is the unsigned one.
  /// </summary>
  private static IrValue? SignClearRemainder(IrBinary rem, IrValueFacts facts, IrBasicBlock block) {
    if (rem.Rhs is not IrConstantInt constant)
      return null;
    var bits = facts.KnownBitsAt(rem.Lhs, block);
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
