using System.Numerics;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Folds what an operand's known bits settle (O0222, O0223, the bit half of O0218): a comparison
/// with a constant that a known bit contradicts, an AND whose mask selects only known-zero bits
/// (<c>(n * 4) AND 3</c> is 0) or every bit that could be one (<c>(n AND 7) AND 15</c> is
/// <c>n AND 7</c>), and a signed remainder by a power of two of a value whose sign bit is known clear,
/// which is the AND it equals there. A remainder by a constant folds to the residue the congruence
/// proves (O0223). The facts come from the reduced product in <see cref="IrValueFacts"/>;
/// general comparison folding is <see cref="RangeCheckElim"/>'s.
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
        IrCmp compare => DecideCompare(compare, facts, block),
        IrBinary { Op: IrBinaryOp.And } and => SimplifyAnd(and, facts, block),
        IrBinary { Op: IrBinaryOp.SRem or IrBinaryOp.URem, Rhs: IrConstantInt } rem
          => FoldRemainder(rem, facts, block)
            ?? (rem.Op == IrBinaryOp.SRem ? SignClearRemainder(rem, facts, block) : null),
        _ => null,
      };
      if (replacement is not null)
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

  /// <summary><c>x AND M</c>: 0 when M selects only known-zero bits of x, x when M keeps every bit x could have set.</summary>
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

  /// <summary>
  /// <c>x MOD d</c> is a literal when the dividend's congruence fixes its residue modulo |d|. A signed
  /// remainder truncates toward zero, so a nonzero residue also needs the dividend's sign.
  /// </summary>
  private static IrConstantInt? FoldRemainder(IrBinary rem, IrValueFacts facts, IrBasicBlock block) {
    var type = rem.Type;
    if (!type.IsInteger || type.Bits is <= 1 or > 64 || type.IsUnsigned && type.Bits == 64
        || rem.Rhs is not IrConstantInt divisor || divisor.Type != type || rem.Lhs.Type != type
        || type.Signed != (rem.Op == IrBinaryOp.SRem))
      return null;
    var d = type.Signed ? IrConstFold.Wrap(divisor.Value, type) : (long)divisor.ZeroExtended;
    // Signed MIN / -1 may trap on a target; do not remove that operation.
    if (d is 0 or -1 or long.MinValue)
      return null;
    var modulus = (BigInteger)Math.Abs(d);
    var range = facts.RangeAt(rem.Lhs, block);
    if (range.IsEmpty || range.IsTop)
      return null;
    if (MathematicalResidue(rem.Lhs, modulus, range, facts, block) is not { } residue)
      return null;

    if (residue == 0 || !type.Signed)
      return new IrConstantInt(type, residue);
    return range.Lo >= 0 ? new IrConstantInt(type, residue)
      : range.Hi <= 0 ? new IrConstantInt(type, residue - (long)modulus) : null;
  }

  /// <summary>The canonical residue of the dividend's value modulo <paramref name="modulus"/>, if proven.</summary>
  private static long? MathematicalResidue(
      IrValue value, BigInteger modulus, ValueRange range, IrValueFacts facts, IrBasicBlock block) {
    static long? Residue(ValueCongruence congruence, BigInteger offset, BigInteger modulus)
      => congruence.Modulus.IsZero || (congruence.Modulus % modulus).IsZero
        ? (long)(((congruence.Residue - offset) % modulus + modulus) % modulus) : null;

    // Value-space congruences survive arithmetic that ranges prove exact, even across zero.
    if (Residue(facts.MathematicalCongruence(value), BigInteger.Zero, modulus) is { } exact)
      return exact;

    // Pattern congruences: a pattern is the value when non-negative and the value plus 2^width when
    // negative; across zero only a modulus dividing 2^width agrees on both.
    var span = BigInteger.One << value.Type.Bits;
    var pattern = facts.CongruenceAt(value, block);
    if (range.Lo >= 0 || (span % modulus).IsZero)
      return Residue(pattern, BigInteger.Zero, modulus);
    return range.Hi < 0 ? Residue(pattern, span, modulus) : null;
  }

  /// <summary>
  /// <c>x MOD 2^k</c> with x's sign bit known clear is <c>x AND (2^k - 1)</c>: a signed remainder of a
  /// non-negative dividend is the unsigned one.
  /// </summary>
  private static IrValue? SignClearRemainder(IrBinary rem, IrValueFacts facts, IrBasicBlock block) {
    if (rem.Rhs is not IrConstantInt { Value: > 0 and var divisor } || (divisor & (divisor - 1)) != 0)
      return null;
    var bits = facts.KnownBitsAt(rem.Lhs, block);
    if (bits.Width == 0 || (bits.Zero & (1UL << (bits.Width - 1))) == 0)
      return null;
    return new IrBinary(IrBinaryOp.And, rem.Lhs, new IrConstantInt(rem.Type, divisor - 1));
  }

  private static ulong Mask(int width) => width switch { <= 0 => 0, >= 64 => ulong.MaxValue, _ => (1UL << width) - 1 };
}
