using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0115: specialize the first iteration and the remaining iterations of a counted loop.</summary>
public static class LoopPeeling {

  private const int _MAX_INSTRUCTIONS = 96;

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var analyses = new IrAnalysisManager(fn);
    return RunCore(fn, analyses);
  }

  public static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return IrPassResult.Unchanged;

    return RunCore(fn, analyses) == 0 ? IrPassResult.Unchanged : IrPassResult.Changed(1);
  }

  private static int RunCore(IrFunction fn, IrAnalysisManager analyses) {
    var loops = analyses.Get(IrAnalyses.Loops);
    var evolution = analyses.Get(IrAnalyses.ScalarEvolution);
    var addressed = fn.AddressTakenBlocks();
    foreach (var loop in loops.Loops)
      if (Match(fn, loop, evolution, addressed) is { } candidate) {
        Peel(fn, candidate);
        return 1; // analyses are invalid after cloning; the pipeline revisits on its next sweep
      }
    return 0;
  }

  private sealed record Candidate(IrBasicBlock Header, IrBasicBlock Preheader, IrBasicBlock Entry,
    IrBasicBlock Latch, IReadOnlyList<IrBasicBlock> Body, IrCondBr Branch, bool FirstOutcome);

  private static Candidate? Match(IrFunction fn, IrLoopAnalysis.Loop loop, IrScalarEvolution evolution,
      HashSet<IrBasicBlock> addressed) {
    var header = loop.Header;
    if (header.IsSourceEmptyLoopHeader || loop.Preheader is not { } preheader
        || loop.Latches.Count != 1 || loop.SubLoops.Count != 0
        || loop.ExitingBlocks.Count != 1 || !ReferenceEquals(loop.ExitingBlocks[0], header)
        || loop.ExitBlocks.Count != 1 || loop.Blocks.Any(addressed.Contains)
        || header.Terminator is not IrCondBr { Condition: IrCmp test } guard
        || !ReferenceEquals(test.Parent, header)
        || header.Instructions.Count != header.Phis.Count() + 2
        || test.Users.Any(user => !ReferenceEquals(user, guard)))
      return null;

    var entry = loop.Contains(guard.IfTrue) ? guard.IfTrue : guard.IfFalse;
    var latch = loop.Latches[0];
    if (ReferenceEquals(entry, header) || entry.Phis.Any()
        || latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header))
      return null;

    var body = fn.Blocks.Where(b => loop.Contains(b) && !ReferenceEquals(b, header)).ToList();
    if (body.Sum(b => b.Instructions.Count) > _MAX_INSTRUCTIONS
        || body.Any(b => b.Instructions.Any(i => i is IrAlloca or IrInlineAsm))
        || body.Any(b => b.Predecessors.Any(p => !loop.Contains(p))
          || b.Terminator is not (IrBr or IrCondBr)
          || b.Successors.Any(s => !loop.Contains(s))))
      return null;

    var branches = body.Select(b => b.Terminator).OfType<IrCondBr>().ToArray();
    if (branches.Length != 1 || ReferenceEquals(branches[0].IfTrue, branches[0].IfFalse)
        || branches[0].Condition is not IrCmp special
        || special.Parent is not { } comparisonBlock || !body.Contains(comparisonBlock)
        || evolution.ExactTripCount(loop) is not > 0)
      return null;

    if (!IsAcyclic(body, header) || !CanCarryState(header, preheader, latch, body)
        || !TryFirstOutcome(loop, evolution, special, out var firstOutcome))
      return null;

    return new(header, preheader, entry, latch, body, branches[0], firstOutcome);
  }

  private static bool IsAcyclic(IReadOnlyList<IrBasicBlock> body, IrBasicBlock header) {
    var remaining = body.ToHashSet(ReferenceEqualityComparer.Instance);
    // Topological elimination ignoring the single back edge to the original header.
    while (remaining.Count > 0) {
      var ready = body.Where(b => remaining.Contains(b) && b.Predecessors.All(p =>
        ReferenceEquals(p, header) || !remaining.Contains(p))).ToList();
      if (ready.Count == 0)
        return false;
      foreach (var block in ready)
        remaining.Remove(block);
    }
    return true;
  }

  private static bool CanCarryState(IrBasicBlock header, IrBasicBlock preheader,
      IrBasicBlock latch, IReadOnlyList<IrBasicBlock> body) {
    foreach (var phi in header.Phis)
      if (phi.IncomingBlocks.Count != 2 || phi.IncomingFrom(preheader) is null || phi.IncomingFrom(latch) is null)
        return false;

    // Body definitions may escape only as the latch operands of the existing header phis.
    // These are precisely the values that the peeled iteration hands to the residual loop.
    foreach (var instruction in body.SelectMany(b => b.Instructions))
      foreach (var user in instruction.Users)
        if (user.Parent is not { } where || (!body.Contains(where)
            && (user is not IrPhi phi || !ReferenceEquals(where, header)
              || !ReferenceEquals(phi.IncomingFrom(latch), instruction))))
          return false;
    return true;
  }

  private static bool TryFirstOutcome(IrLoopAnalysis.Loop loop, IrScalarEvolution evolution,
      IrCmp comparison, out bool firstOutcome) {
    firstOutcome = false;
    if (comparison.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne or IrCmpPred.Slt
        or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge))
      return false;
    var phi = comparison.Lhs as IrPhi ?? comparison.Rhs as IrPhi;
    var literal = ReferenceEquals(phi, comparison.Lhs) ? comparison.Rhs : comparison.Lhs;
    if (phi is null || !ReferenceEquals(phi.Parent, loop.Header)
        || literal is not IrConstantInt target || !Equals(target.Type, phi.Type)
        || !phi.Type.Signed || phi.Type.Bits is not (8 or 16 or 32 or 64)
        || evolution.RecurrenceFor(phi) is not { Start: IrConstantInt start, Step: IrConstantInt step } recurrence
        || !ReferenceEquals(recurrence.Loop, loop) || !Equals(start.Type, phi.Type)
        || !Equals(step.Type, phi.Type) || step.IsZero
        || evolution.ExactTripCount(loop) is not { } trips || trips <= 0)
      return false;

    // Prove the arithmetic progression never wraps, including the final latch update.
    // A nonzero, monotone progression cannot revisit its first value.
    var bound = (Int128)1 << (phi.Type.Bits - 1);
    var end = (Int128)start.Value + (Int128)step.Value * trips;
    if (start.Value < -bound || start.Value >= bound || step.Value < -bound || step.Value >= bound
        || target.Value < -bound || target.Value >= bound || end < -bound || end >= bound)
      return false;

    var predicate = comparison.Pred;
    if (!ReferenceEquals(phi, comparison.Lhs))
      predicate = predicate switch {
        IrCmpPred.Slt => IrCmpPred.Sgt, IrCmpPred.Sle => IrCmpPred.Sge,
        IrCmpPred.Sgt => IrCmpPred.Slt, IrCmpPred.Sge => IrCmpPred.Sle,
        _ => predicate,
      };

    firstOutcome = Holds(predicate, start.Value, target.Value);
    if (trips == 1)
      return true; // the residual body is never entered

    var second = (long)((Int128)start.Value + step.Value);
    var last = (long)(end - step.Value);
    var low = Math.Min(second, last);
    var high = Math.Max(second, last);
    // For equality, equal outcomes at the endpoints alone do not exclude an interior hit.
    if (predicate is IrCmpPred.Eq or IrCmpPred.Ne && low != high && target.Value >= low && target.Value <= high)
      return false;
    return Holds(predicate, low, target.Value) != firstOutcome
      && Holds(predicate, high, target.Value) != firstOutcome;
  }

  private static bool Holds(IrCmpPred predicate, long value, long target) => predicate switch {
    IrCmpPred.Eq => value == target,
    IrCmpPred.Ne => value != target,
    IrCmpPred.Slt => value < target,
    IrCmpPred.Sle => value <= target,
    IrCmpPred.Sgt => value > target,
    IrCmpPred.Sge => value >= target,
    _ => throw new ArgumentOutOfRangeException(nameof(predicate)),
  };

  private static void Peel(IrFunction fn, Candidate loop) {
    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    var phis = loop.Header.Phis.ToList();
    foreach (var phi in phis)
      seed[phi] = phi.IncomingFrom(loop.Preheader)!;

    var prefix = UniquePrefix(fn);
    var copies = IrCloner.Clone(fn, loop.Body, seed, prefix, out var values);
    var peeledLatch = copies[loop.Latch];
    ((IrBr)loop.Preheader.Terminator!).Target = copies[loop.Entry];

    foreach (var phi in phis) {
      var carried = phi.IncomingFrom(loop.Latch)!;
      phi.RemoveIncoming(loop.Preheader);
      phi.AddIncoming(values.GetValueOrDefault(carried, carried), peeledLatch);
    }

    // Leave the edges and their phi operands intact until ordinary CFG cleanup folds
    // these constant branches. The cloned latch already targets the original header.
    var peeledBranch = (IrCondBr)values[loop.Branch];
    var type = loop.Branch.Condition.Type;
    peeledBranch.SetOperand(0, new IrConstantInt(type, loop.FirstOutcome ? 1 : 0));
    loop.Branch.SetOperand(0, new IrConstantInt(type, loop.FirstOutcome ? 0 : 1));
  }

  private static string UniquePrefix(IrFunction fn) {
    for (var suffix = 1; ; ++suffix) {
      var prefix = $"peel{suffix}.";
      if (fn.Blocks.All(b => !b.Label.StartsWith(prefix, StringComparison.Ordinal)))
        return prefix;
    }
  }
}
