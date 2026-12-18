namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Shared query facade over the reduced integer product and independently cached pointer domains.
/// </summary>
public sealed class IrValueFacts {
  private readonly IrCongruenceAnalysis _congruences;
  private readonly IrNullnessAnalysis _nullness;
  private readonly IrAlignmentAnalysis _alignment;

  internal IrValueFacts(
      IrCongruenceAnalysis congruences,
      IrNullnessAnalysis nullness,
      IrAlignmentAnalysis alignment) {
    this._congruences = congruences;
    this._nullness = nullness;
    this._alignment = alignment;
  }

  /// <summary>Integer interval at a program point, including dominating branch refinement.</summary>
  public ValueRange RangeAt(IrValue value, IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(value);
    ArgumentNullException.ThrowIfNull(block);
    return this._congruences.FactsAt(value, block).Range;
  }

  /// <summary>Known-zero/known-one bits valid everywhere the SSA value is defined.</summary>
  public IrKnownBitsAnalysis.KnownBits KnownBits(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    return this._congruences.FactsFor(value).Bits;
  }

  /// <summary>Known bits at a program point, including interval and congruence reductions.</summary>
  public IrKnownBitsAnalysis.KnownBits KnownBitsAt(IrValue value, IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(value);
    ArgumentNullException.ThrowIfNull(block);
    return this._congruences.FactsAt(value, block).Bits;
  }

  /// <summary>Congruence of the unsigned bit pattern at a program point.</summary>
  public ValueCongruence CongruenceAt(IrValue value, IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(value);
    ArgumentNullException.ThrowIfNull(block);
    return this._congruences.FactsAt(value, block).Congruence;
  }

  /// <summary>
  /// Congruence of the value as its type interprets it, valid everywhere the SSA value is defined.
  /// Unlike <see cref="CongruenceAt"/> it keeps odd factors of signed values that cross zero.
  /// </summary>
  public ValueCongruence MathematicalCongruence(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    return this._congruences.MathematicalFor(value);
  }

  /// <summary>Pointer nullness at a program point.</summary>
  public IrNullness NullnessAt(IrValue value, IrBasicBlock block) => this._nullness.At(value, block);

  /// <summary>Minimum power-of-two pointer alignment known at a program point; one means unknown.</summary>
  public ulong AlignmentAt(IrValue value, IrBasicBlock block) => this._alignment.MinimumAt(value, block);

  /// <summary>
  /// Decides an alignment comparison under an additional branch assumption that has not yet become
  /// a dominating CFG fact. This is the shared path-fact entry used by versioning/speculation.
  /// </summary>
  public bool? DecideAlignmentUnder(
      IrCmp comparison,
      IrCmp assumption,
      bool assumptionOutcome,
      IrBasicBlock block)
    => this._alignment.DecideUnder(comparison, assumption, assumptionOutcome, block);

  /// <summary>
  /// Decides a comparison when one of the shared domains proves its result at <paramref name="block"/>.
  /// Unknown means exactly that: consumers must leave the comparison intact.
  /// </summary>
  public bool? Decide(IrCmp comparison, IrBasicBlock block) {
    ArgumentNullException.ThrowIfNull(comparison);
    ArgumentNullException.ThrowIfNull(block);

    if (this.DecideInteger(comparison, block) is { } integerDecision)
      return integerDecision;

    if (this._alignment.Decide(comparison, block) is { } alignmentDecision)
      return alignmentDecision;

    if (!IrNullnessAnalysis.TryNullTest(comparison, out var value, out var trueMeansNull))
      return null;
    return this.NullnessAt(value, block) switch {
      IrNullness.Null => trueMeansNull,
      IrNullness.NonNull => !trueMeansNull,
      _ => null,
    };
  }

  /// <summary>Decides integer comparisons only, leaving pointer-specific proofs to the pointer consumers.</summary>
  internal bool? DecideInteger(IrCmp comparison, IrBasicBlock block) {
    if (!ReducedIntegerFacts.Supports(comparison.Lhs.Type) || !comparison.Lhs.Type.SameStorage(comparison.Rhs.Type))
      return null;
    // Value facts first; order relations between the operands (O0157) decide what no interval can.
    return this.DecideReduced(comparison, block) ?? this._congruences.Ranges?.DecideRelation(comparison, block);
  }

  private bool? DecideReduced(IrCmp comparison, IrBasicBlock block) {
    var left = this._congruences.FactsAt(comparison.Lhs, block);
    var right = this._congruences.FactsAt(comparison.Rhs, block);

    if (comparison.Pred is IrCmpPred.Eq or IrCmpPred.Ne) {
      // Equality is a comparison of patterns, even when the operands have different signedness.
      var disjoint = left.PatternHi < right.PatternLo || right.PatternHi < left.PatternLo
        || (left.Bits.One & right.Bits.Zero) != 0 || (right.Bits.One & left.Bits.Zero) != 0
        || !left.Congruence.MayIntersect(right.Congruence);
      if (disjoint)
        return comparison.Pred == IrCmpPred.Ne;
      if (left.PatternLo == left.PatternHi && right.PatternLo == right.PatternHi)
        return comparison.Pred == IrCmpPred.Eq;
      return null;
    }

    return IrRangeAnalysis.CanCompare(comparison.Pred, comparison.Lhs.Type, comparison.Rhs.Type, left.Range, right.Range)
      ? IrRangeAnalysis.DecideFrom(comparison.Pred, left.Range, right.Range) : null;
  }
}
