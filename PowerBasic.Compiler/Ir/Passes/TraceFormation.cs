using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0106: removes small reconvergences from single-entry traces without speculation.</summary>
public static class TraceFormation {

  private sealed record Candidate(IrBasicBlock Join, IReadOnlyList<IrBasicBlock> Predecessors,
    IReadOnlyList<IrBasicBlock> Exits, IReadOnlyList<IrInstruction> Escaping);

  private sealed record TailCopy(IrBasicBlock Block, IReadOnlyDictionary<IrValue, IrValue> Values);

  /// <summary>Duplicates one eligible join, or returns zero without changing the function.</summary>
  public static int Run(IrFunction fn, int duplicationBudget) => Run(fn, duplicationBudget, fn?.Module?.Profile);

  /// <summary>Ranks eligible trace joins by observed edge counts, falling back to static likelihoods.</summary>
  /// <param name="keepSelectedStoreLatches">
  /// Keeps a loop body's join that stores one of its own phis - the reconvergence of a selected value - for
  /// O0074's packed min/max recognizer, which needs that diamond if-converted rather than duplicated.
  /// </param>
  public static int Run(IrFunction fn, int duplicationBudget, IrProfile? profile, bool keepSelectedStoreLatches = false) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentOutOfRangeException.ThrowIfNegative(duplicationBudget);
    if (duplicationBudget == 0 || fn.HasErrorHandler || fn.HasInlineAsm || fn.Entry is null)
      return 0;

    var dominators = IrDominators.Build(fn)!;
    var addressed = fn.AddressTakenBlocks();
    Candidate? best = null;
    var bestObserved = 0d;
    var bestLikelihood = 0d;
    foreach (var join in fn.Blocks) {
      if (!dominators.IsReachable(join) || join.IsSourceEmptyLoopHeader || addressed.Contains(join))
        continue;
      if (keepSelectedStoreLatches && (IsSelectedStoreLatch(join, dominators) || IsConditionalCountLatch(join, dominators))
          || Match(join, dominators, addressed, duplicationBudget) is not { } candidate)
        continue;
      var observed = profile is null ? 0d : candidate.Predecessors.Sum(p => (double)profile.GetEdgeCount(p, join));
      var likelihood = candidate.Predecessors.Sum(p => EdgeLikelihood(p, join));
      if (best is not null && (observed < bestObserved
          || observed == bestObserved && likelihood <= bestLikelihood))
        continue;
      best = candidate;
      bestObserved = observed;
      bestLikelihood = likelihood;
    }

    if (best is null)
      return 0;
    Duplicate(fn, best);
    return 1;
  }

  // The join of a loop body that stores its own phi (possibly narrowed, as a clamped byte store is),
  // or that a conditionally storing IF arm falls into (the packed select, ABS and saturating pack
  // recognizers' shape), and then reaches the loop's header, directly or through the FOR increment block.
  private static bool IsSelectedStoreLatch(IrBasicBlock join, IrDominators dominators) {
    if (!join.Instructions.OfType<IrStore>().Any(store => (store.Value is IrCast { Op: IrCastOp.Trunc } narrow
          ? narrow.Value : store.Value) is IrPhi phi && ReferenceEquals(phi.Parent, join))
        && !join.Predecessors.Any(arm => arm.Terminator is IrBr && arm.Instructions.OfType<IrStore>().Any()))
      return false;
    var block = join;
    for (var hop = 0; hop < 2 && block.Terminator is IrBr { Target: var next }; ++hop, block = next)
      if (dominators.Dominates(next, join))
        return true;
    return false;
  }

  // The latch that merges a conditionally incremented counter (O0150's equality count): duplicating it
  // gives the loop two latches, and the packed count recognizer needs the single-latch counted loop.
  private static bool IsConditionalCountLatch(IrBasicBlock join, IrDominators dominators) {
    if (join.Terminator is not IrBr { Target: var header } || !dominators.Dominates(header, join))
      return false;
    return join.Phis.Any(phi => phi.Users.Any(user => user is IrPhi carried && ReferenceEquals(carried.Parent, header))
      && phi.Operands.Any(value => value is IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } step
        && step.Lhs is IrPhi counter && ReferenceEquals(counter.Parent, header)));
  }

  private static double EdgeLikelihood(IrBasicBlock source, IrBasicBlock target) {
    if (source.Terminator is not IrCondBr branch)
      return 1;
    var other = ReferenceEquals(branch.IfTrue, target) ? branch.IfFalse : branch.IfTrue;
    var targetReturns = target.Terminator is IrRet or IrUnreachable;
    var otherReturns = other.Terminator is IrRet or IrUnreachable;
    return targetReturns == otherReturns ? 0.5 : otherReturns ? 0.8 : 0.2;
  }

  private static Candidate? Match(IrBasicBlock join, IrDominators dominators,
      IReadOnlySet<IrBasicBlock> addressed, int budget) {
    var predecessors = join.Predecessors.ToArray();
    // At least one direct jump must disappear. Conditional edges can receive a separate tail
    // but cloning a join reached exclusively by conditional branches removes no such jump.
    if (predecessors.Length < 2 || !predecessors.Any(p => p.Terminator is IrBr)
        || predecessors.Any(p => !IsIncomingEdge(p, join) || !dominators.IsReachable(p)
          || dominators.Dominates(join, p) || p.IsSourceEmptyLoopHeader || addressed.Contains(p)))
      return null;
    if (join.Terminator is not (IrBr or IrRet or IrCondBr))
      return null;

    var exits = join.Successors.ToArray();
    if (exits.Length == 2 && ReferenceEquals(exits[0], exits[1]))
      return null; // phi incomings are predecessor-indexed, not parallel-edge-indexed

    var body = join.Instructions.Where(i => i is not IrPhi && !i.IsTerminator).ToArray();
    var extraCopies = predecessors.Length - 1;
    var extraTerminators = Math.Max(0, predecessors.Count(p => p.Terminator is IrCondBr) - 1);
    // Calls, allocas, indirect control flow and future instruction kinds require their own
    // cloning/profitability contract. No instruction is hoisted above an incoming edge.
    if (body.Length == 0 || extraTerminators > budget
        || body.Length > (budget - extraTerminators) / extraCopies || body.Any(i => !IsSupported(i)))
      return null;

    var escaping = join.Instructions.Where(i => !i.Type.IsVoid && i.Users.Any(user =>
      !ReferenceEquals(user.Parent, join) && !IsBoundaryPhiUse(i, user, join, exits))).ToArray();
    if (escaping.Length > 0 && (exits.Length != 1 || addressed.Contains(exits[0])
        || exits[0].Predecessors.Count() != 1 || dominators.Dominates(exits[0], join)
        || !CanMergeEscapes(escaping, join, exits, dominators)))
      return null;
    if (escaping.Length > budget - extraTerminators - body.Length * extraCopies)
      return null;

    return new(join, predecessors, exits, escaping);
  }

  private static bool IsIncomingEdge(IrBasicBlock source, IrBasicBlock target)
    => source.Terminator is IrBr
      || source.Terminator is IrCondBr branch
        && (ReferenceEquals(branch.IfTrue, target) != ReferenceEquals(branch.IfFalse, target));

  private static bool IsSupported(IrInstruction instruction)
    => instruction is IrBinary or IrCmp or IrCast or IrSelect or IrLoad or IrStore or IrGep or IrFarPtr or IrFNeg;

  private static bool CanMergeEscapes(IEnumerable<IrInstruction> values, IrBasicBlock join,
      IReadOnlyList<IrBasicBlock> exits, IrDominators dominators) {
    var exit = exits[0];
    foreach (var value in values)
      foreach (var user in value.Users) {
        if (ReferenceEquals(user.Parent, join) || IsBoundaryPhiUse(value, user, join, exits))
          continue;
        if (user is IrPhi phi) {
          for (var i = 0; i < phi.IncomingBlocks.Count; ++i)
            if (ReferenceEquals(phi.GetOperand(i), value) && !dominators.Dominates(exit, phi.IncomingBlocks[i]))
              return false;
        } else if (user.Parent is not { } parent || !dominators.Dominates(exit, parent))
          return false;
      }
    return true;
  }

  private static bool IsBoundaryPhiUse(IrValue value, IrInstruction user, IrBasicBlock join,
      IReadOnlyList<IrBasicBlock> exits) {
    if (user is not IrPhi phi || phi.Parent is not { } parent || !exits.Contains(parent))
      return false;
    for (var i = 0; i < phi.IncomingBlocks.Count; ++i)
      if (ReferenceEquals(phi.GetOperand(i), value) && !ReferenceEquals(phi.IncomingBlocks[i], join))
        return false;
    return true;
  }

  private static void Duplicate(IrFunction fn, Candidate candidate) {
    var join = candidate.Join;
    var copies = candidate.Predecessors.Select(predecessor => CopyInto(fn, join, predecessor)).ToArray();

    foreach (var exit in candidate.Exits)
      foreach (var phi in exit.Phis.ToArray()) {
        var incoming = phi.IncomingFrom(join)!;
        phi.RemoveIncoming(join);
        foreach (var copy in copies)
          phi.AddIncoming(copy.Values.GetValueOrDefault(incoming, incoming), copy.Block);
      }

    // A sole continuation dominates every ordinary external use of the original definition.
    // Merge there rather than letting an arm-local value escape its dominance region.
    foreach (var value in candidate.Escaping) {
      var phi = candidate.Exits[0].AppendPhi(new IrPhi(value.Type));
      foreach (var copy in copies)
        phi.AddIncoming(copy.Values[value], copy.Block);
      value.ReplaceAllUsesWith(phi);
    }
    fn.RemoveBlock(join);
    PlaceEdgeCopies(fn, candidate.Predecessors, copies);
  }

  private static TailCopy CopyInto(IrFunction fn, IrBasicBlock join, IrBasicBlock predecessor) {
    var values = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    var prefix = $"trace.{predecessor.ProfileId}.";
    while (fn.Blocks.Any(block => block.Label == prefix + join.Label))
      prefix += ".";
    var clone = IrCloner.Clone(fn, [join], values, prefix)[join];

    // IrCloner preserves all phi edges by default. This copy has exactly one incoming context.
    foreach (var phi in join.Phis) {
      var incoming = phi.IncomingFrom(predecessor)!;
      var copiedPhi = (IrPhi)values[phi];
      copiedPhi.ReplaceAllUsesWith(incoming);
      copiedPhi.EraseFromParent();
      values[phi] = incoming;
    }

    if (predecessor.Terminator is IrCondBr branch) {
      if (ReferenceEquals(branch.IfTrue, join))
        branch.IfTrue = clone;
      else
        branch.IfFalse = clone;
      return new(clone, values);
    }

    predecessor.Terminator!.EraseFromParent();
    foreach (var instruction in clone.Instructions.ToArray()) {
      clone.Remove(instruction);
      predecessor.Append(instruction);
    }
    fn.RemoveBlock(clone);
    return new(predecessor, values);
  }

  private static void PlaceEdgeCopies(IrFunction fn, IReadOnlyList<IrBasicBlock> predecessors, TailCopy[] copies) {
    var after = new Dictionary<IrBasicBlock, IrBasicBlock>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < copies.Length; ++i)
      if (!ReferenceEquals(predecessors[i], copies[i].Block))
        after.Add(predecessors[i], copies[i].Block);
    if (after.Count == 0)
      return;
    var split = new HashSet<IrBasicBlock>(after.Values, ReferenceEqualityComparer.Instance);
    var order = new List<IrBasicBlock>(fn.Blocks.Count);
    foreach (var block in fn.Blocks) {
      if (split.Contains(block))
        continue;
      order.Add(block);
      if (after.TryGetValue(block, out var copy))
        order.Add(copy);
    }
    fn.ReorderBlocks(order);
  }
}
