namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Shared scalar-evolution facts for natural loops. The bootstrap domain recognizes integer additive recurrences
/// of the form <c>{start,+,step}</c> and proves exact trip counts for canonical header comparisons with constant
/// start, step and limit. It deliberately models the IR's fixed-width wrapping arithmetic instead of assuming
/// mathematical integers or no-wrap flags the IR does not carry.
/// </summary>
public sealed class IrScalarEvolution {

  /// <summary>One loop-carried additive recurrence.</summary>
  public sealed record AddRecurrence(
    IrLoopAnalysis.Loop Loop,
    IrPhi Phi,
    IrValue Start,
    IrValue Step,
    IrBinary Update);

  private readonly Dictionary<IrPhi, AddRecurrence> _byPhi =
    new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrLoopAnalysis.Loop, List<AddRecurrence>> _byLoop =
    new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrLoopAnalysis.Loop, long?> _tripCounts =
    new(ReferenceEqualityComparer.Instance);

  private IrScalarEvolution(IrFunction function, IrLoopAnalysis loops) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(loops);

    foreach (var loop in loops.Loops) {
      var recurrences = FindRecurrences(loop);
      this._byLoop[loop] = recurrences;
      foreach (var recurrence in recurrences)
        this._byPhi[recurrence.Phi] = recurrence;
      this._tripCounts[loop] = ExactTripCount(loop, recurrences);
    }
  }

  /// <summary>Builds scalar-evolution facts from the shared natural-loop forest.</summary>
  internal static IrScalarEvolution Build(IrFunction function, IrLoopAnalysis loops)
    => new(function, loops);

  /// <summary>Returns the additive recurrence carried by a phi, or null when the phi is not a supported recurrence.</summary>
  public AddRecurrence? RecurrenceFor(IrPhi phi) {
    ArgumentNullException.ThrowIfNull(phi);
    return this._byPhi.GetValueOrDefault(phi);
  }

  /// <summary>All supported additive recurrences directly discovered for a loop header.</summary>
  public IReadOnlyList<AddRecurrence> RecurrencesFor(IrLoopAnalysis.Loop loop) {
    ArgumentNullException.ThrowIfNull(loop);
    return this._byLoop.TryGetValue(loop, out var recurrences) ? recurrences : [];
  }

  /// <summary>
  /// Exact number of body entries for the canonical header test, or null when the count is unknown or cannot
  /// be represented as an Int64. Zero is a valid exact result for a loop whose first header test fails.
  /// </summary>
  public long? ExactTripCount(IrLoopAnalysis.Loop loop) {
    ArgumentNullException.ThrowIfNull(loop);
    return this._tripCounts.GetValueOrDefault(loop);
  }

  /// <summary>
  /// Exact body-count expression for a single-exit canonical loop, or null when no proof is available.
  /// The existing ExactTripCount query instead describes the header test even for loops with early exits.
  /// </summary>
  public IrTripCount.Result? TripCountFor(IrLoopAnalysis.Loop loop, IrValueFacts facts) {
    ArgumentNullException.ThrowIfNull(loop);
    ArgumentNullException.ThrowIfNull(facts);
    if (loop.Header.Parent is { HasErrorHandler: true }
        || loop.ExitingBlocks.Count != 1 || !ReferenceEquals(loop.ExitingBlocks[0], loop.Header)
        || loop.UniqueEnteringBlock is not { } entry)
      return null;
    if (this.ExactTripCount(loop) is { } count)
      return new IrTripCount.Constant(count);
    if (MatchTest(loop, this.RecurrencesFor(loop)) is not { } shape)
      return null;

    var (recurrence, bound, predicate) = shape;
    var type = recurrence.Phi.Type;
    if (type.Bits is not (8 or 16 or 32)
        || !Equals(recurrence.Start.Type, type) || !Equals(bound.Type, type)
        || !Equals(recurrence.Step.Type, type))
      return null;

    var signed = predicate is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge;
    if (signed != type.Signed)
      return null; // the interval domain uses the type's mathematical interpretation

    var limits = ValueRange.OfType(type);
    var startRange = facts.RangeAt(recurrence.Start, entry);
    var boundRange = facts.RangeAt(bound, entry);
    var stepRange = facts.RangeAt(recurrence.Step, entry);
    if (startRange.IsEmpty || boundRange.IsEmpty || stepRange.IsEmpty
        || startRange.Lo < limits.Lo || startRange.Hi > limits.Hi
        || boundRange.Lo < limits.Lo || boundRange.Hi > limits.Hi
        || stepRange.Lo < limits.Lo || stepRange.Hi > limits.Hi)
      return null;

    // Include the increment that leaves the loop; a bound at the machine edge is not enough.
    var proven = predicate switch {
      IrCmpPred.Slt or IrCmpPred.Ult => stepRange.Lo > 0 && boundRange.Hi + stepRange.Hi - 1 <= limits.Hi,
      IrCmpPred.Sle or IrCmpPred.Ule => stepRange.Lo > 0 && boundRange.Hi + stepRange.Hi <= limits.Hi,
      IrCmpPred.Sgt or IrCmpPred.Ugt => stepRange.Hi < 0 && boundRange.Lo + stepRange.Lo + 1 >= limits.Lo,
      IrCmpPred.Sge or IrCmpPred.Uge => stepRange.Hi < 0 && boundRange.Lo + stepRange.Lo >= limits.Lo,
      _ => false,
    };
    return proven ? new IrTripCount.Symbolic(recurrence.Start, bound, recurrence.Step, predicate) : null;
  }

  /// <summary>Whether a value is structurally loop-invariant.</summary>
  public static bool IsLoopInvariant(IrValue value, IrLoopAnalysis.Loop loop) {
    ArgumentNullException.ThrowIfNull(value);
    ArgumentNullException.ThrowIfNull(loop);
    return value is not IrInstruction { Parent: { } block } || !loop.Contains(block);
  }

  /// <summary>
  /// Tests a short-trip profitability cutoff. A false answer includes unknown counts.
  /// </summary>
  internal static bool HasTripCountAtMost(IrLoopAnalysis.Loop loop, int maximumTrips)
    => ExactTripCount(loop, FindRecurrences(loop)) is { } trips && trips <= maximumTrips;

  // Discover fresh recurrence facts without running trip-count simulation, for transforms that only need the shape.
  internal static List<AddRecurrence> FindRecurrences(IrLoopAnalysis.Loop loop) {
    var result = new List<AddRecurrence>();
    if (loop.UniqueEnteringBlock is not { } preheader || loop.Latches.Count != 1)
      return result;
    var latch = loop.Latches[0];

    foreach (var phi in loop.Header.Phis) {
      if (!phi.Type.IsInteger
          || phi.IncomingFrom(preheader) is not { } start
          || phi.IncomingFrom(latch) is not IrBinary { Op: IrBinaryOp.Add } update
          || !ReferenceEquals(update.Parent, latch)
          || !Equals(update.Type, phi.Type))
        continue;

      IrValue? step = null;
      if (ReferenceEquals(update.Lhs, phi) && IsLoopInvariant(update.Rhs, loop))
        step = update.Rhs;
      else if (ReferenceEquals(update.Rhs, phi) && IsLoopInvariant(update.Lhs, loop))
        step = update.Lhs;

      if (step is null || !Equals(step.Type, phi.Type))
        continue;
      result.Add(new(loop, phi, start, step, update));
    }

    return result;
  }

  private static long? ExactTripCount(IrLoopAnalysis.Loop loop, IReadOnlyList<AddRecurrence> recurrences) {
    if (MatchTest(loop, recurrences) is not { } shape)
      return null;
    var (recurrence, bound, predicate) = shape;
    if (recurrence.Start is not IrConstantInt start || recurrence.Step is not IrConstantInt step
        || bound is not IrConstantInt limit
        || !Equals(start.Type, recurrence.Phi.Type) || !Equals(step.Type, recurrence.Phi.Type)
        || !Equals(limit.Type, recurrence.Phi.Type))
      return null;
    return IrTripCount.Calculate(recurrence.Phi.Type, start.Value, limit.Value, step.Value, predicate);
  }

  private static (AddRecurrence Recurrence, IrValue Bound, IrCmpPred Predicate)? MatchTest(
      IrLoopAnalysis.Loop loop, IReadOnlyList<AddRecurrence> recurrences) {
    if (loop.Header.Terminator is not IrCondBr { Condition: IrCmp comparison } branch)
      return null;
    var trueInside = loop.Contains(branch.IfTrue);
    var falseInside = loop.Contains(branch.IfFalse);
    if (trueInside == falseInside)
      return null;
    var predicate = trueInside ? comparison.Pred : Negate(comparison.Pred);
    if (predicate is null)
      return null;

    if (comparison.Lhs is IrPhi leftPhi
        && recurrences.FirstOrDefault(candidate => ReferenceEquals(candidate.Phi, leftPhi)) is { } left
        && IsLoopInvariant(comparison.Rhs, loop))
      return (left, comparison.Rhs, predicate.Value);
    if (comparison.Rhs is IrPhi rightPhi
        && recurrences.FirstOrDefault(candidate => ReferenceEquals(candidate.Phi, rightPhi)) is { } right
        && IsLoopInvariant(comparison.Lhs, loop))
      return (right, comparison.Lhs, Swap(predicate.Value));
    return null;
  }

  private static IrCmpPred? Negate(IrCmpPred predicate) => predicate switch {
    IrCmpPred.Eq => IrCmpPred.Ne,
    IrCmpPred.Ne => IrCmpPred.Eq,
    IrCmpPred.Slt => IrCmpPred.Sge,
    IrCmpPred.Sle => IrCmpPred.Sgt,
    IrCmpPred.Sgt => IrCmpPred.Sle,
    IrCmpPred.Sge => IrCmpPred.Slt,
    IrCmpPred.Ult => IrCmpPred.Uge,
    IrCmpPred.Ule => IrCmpPred.Ugt,
    IrCmpPred.Ugt => IrCmpPred.Ule,
    IrCmpPred.Uge => IrCmpPred.Ult,
    _ => null,
  };

  private static IrCmpPred Swap(IrCmpPred predicate) => predicate switch {
    IrCmpPred.Slt => IrCmpPred.Sgt,
    IrCmpPred.Sle => IrCmpPred.Sge,
    IrCmpPred.Sgt => IrCmpPred.Slt,
    IrCmpPred.Sge => IrCmpPred.Sle,
    IrCmpPred.Ult => IrCmpPred.Ugt,
    IrCmpPred.Ule => IrCmpPred.Uge,
    IrCmpPred.Ugt => IrCmpPred.Ult,
    IrCmpPred.Uge => IrCmpPred.Ule,
    _ => predicate,
  };

}
