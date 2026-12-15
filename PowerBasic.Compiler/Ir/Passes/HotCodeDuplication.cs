using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0392 — eliminate weighted transfers into a small shared hot tail at bounded code growth.</summary>
public static class HotCodeDuplication {

  private const int _MAX_PREDECESSORS = 4;
  private const int _MAX_INSTRUCTIONS = 8;
  private const int _MAX_GROWTH = 8;
  private const ulong _MIN_OBSERVATIONS = 32;
  private const int _TRANSFER_COST_PER_INSTRUCTION = 8;

  /// <summary>Runs once, after CFG cleanup, only for the SPEED objective with an observed profile.</summary>
  public static int Run(IrModule module, bool optimizeForSpeed, bool optimizeForSize) {
    ArgumentNullException.ThrowIfNull(module);
    if (!optimizeForSpeed || optimizeForSize || module.Profile is not { } profile)
      return 0;

    var changes = 0;
    foreach (var function in module.Functions)
      changes += Run(function, profile);
    return changes;
  }

  /// <summary>Duplicates at most one eligible shared tail, leaving cold and unprofiled CFGs alone.</summary>
  public static int Run(IrFunction function, IrProfile profile) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(profile);
    if (function.Entry is null || function.HasErrorHandler || function.HasInlineAsm)
      return 0;

    var blocks = function.Blocks.ToArray();
    var dominators = IrDominators.Build(function)!;
    var peak = blocks.Where(dominators.IsReachable)
      .SelectMany(block => block.Successors.Select(target => profile.GetEdgeCount(block, target)))
      .DefaultIfEmpty(0UL).Max();
    if (peak < _MIN_OBSERVATIONS)
      return 0;

    var threshold = Math.Max(_MIN_OBSERVATIONS, peak / 8 + (peak % 8 == 0 ? 0UL : 1UL));
    var addressed = function.AddressTakenBlocks();
    foreach (var tail in blocks) {
      if (!dominators.IsReachable(tail) || ReferenceEquals(tail, function.Entry)
          || addressed.Contains(tail) || tail.IsSourceEmptyLoopHeader
          || tail.Instructions.Count > _MAX_INSTRUCTIONS || tail.Terminator is not (IrRet or IrBr))
        continue;

      var predecessors = tail.Predecessors.ToArray();
      if (predecessors.Length is < 2 or > _MAX_PREDECESSORS
          || predecessors.Any(pred => !dominators.IsReachable(pred) || addressed.Contains(pred)
            || pred.IsSourceEmptyLoopHeader || pred.Terminator is not IrBr
            || dominators.Dominates(tail, pred) || profile.GetEdgeCount(pred, tail) < threshold))
        continue;

      var successor = (tail.Terminator as IrBr)?.Target;
      if (successor is not null && dominators.Dominates(successor, tail))
        continue;
      if (!CanDuplicate(tail, predecessors, successor)
          || !IsProfitable(blocks, tail, predecessors, successor, profile))
        continue;

      Duplicate(function, tail, predecessors, successor);
      return 1;
    }
    return 0;
  }

  private static bool CanDuplicate(IrBasicBlock tail, IrBasicBlock[] predecessors, IrBasicBlock? successor) {
    foreach (var inst in tail.Instructions) {
      // Only instructions whose full semantics the shared cloner carries may move. Late native
      // device and packed-store provenance is intentionally not cloned.
      if (inst is not (IrPhi or IrBinary or IrFNeg or IrCmp or IrCast or IrSelect or IrGep
          or IrFarPtr or IrLoad { IsDeviceRead: false }
          or IrStore { IsPackedMode13Write: false, IsPackedPrivateWrite: false }
          or IrCall or IrBr or IrRet) || inst.Operands.Any(operand => operand is IrBlockAddress))
        return false;

      if (inst is IrPhi phi && (phi.IncomingBlocks.Count != predecessors.Length
          || predecessors.Any(pred => phi.IncomingFrom(pred) is null)))
        return false;

      foreach (var user in inst.Users) {
        if (ReferenceEquals(user.Parent, tail))
          continue;
        if (user is not IrPhi exitPhi || successor is null || !ReferenceEquals(user.Parent, successor))
          return false;
        for (var i = 0; i < exitPhi.IncomingBlocks.Count; ++i)
          if (ReferenceEquals(exitPhi.GetOperand(i), inst) && !ReferenceEquals(exitPhi.IncomingBlocks[i], tail))
            return false;
      }
    }
    return successor is null || successor.Phis.All(phi => phi.IncomingFrom(tail) is not null);
  }

  private static bool IsProfitable(IrBasicBlock[] blocks, IrBasicBlock tail, IrBasicBlock[] predecessors,
      IrBasicBlock? successor, IrProfile profile) {
    var growth = (predecessors.Length - 1) * tail.Instructions.Count;
    if (growth > _MAX_GROWTH)
      return false;

    var remaining = blocks.Where(block => !ReferenceEquals(block, tail)).ToArray();
    // Decimal exactly accommodates sums of several ulong counters without overflow. For an
    // unconditional tail, every arrival also takes its outgoing edge.
    decimal before = 0;
    decimal after = 0;
    foreach (var predecessor in predecessors) {
      var count = profile.GetEdgeCount(predecessor, tail);
      if (!IsAdjacent(blocks, predecessor, tail))
        before += count;
      if (successor is null)
        continue;
      if (!IsAdjacent(blocks, tail, successor))
        before += count;
      if (!IsAdjacent(remaining, predecessor, successor))
        after += count;
    }

    return before - after > growth * _TRANSFER_COST_PER_INSTRUCTION;
  }

  private static bool IsAdjacent(IrBasicBlock[] blocks, IrBasicBlock source, IrBasicBlock target)
    => Array.IndexOf(blocks, target) == Array.IndexOf(blocks, source) + 1;

  private static void Duplicate(IrFunction function, IrBasicBlock tail, IrBasicBlock[] predecessors,
      IrBasicBlock? successor) {
    foreach (var predecessor in predecessors) {
      var values = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
      var copy = IrCloner.Clone(function, [tail], values, "hotdup.")[tail];

      // Resolve entry phis to the value on this edge before moving the copy into its predecessor.
      foreach (var phi in tail.Phis) {
        var clonedPhi = (IrPhi)values[phi];
        var incoming = phi.IncomingFrom(predecessor)!;
        clonedPhi.ReplaceAllUsesWith(incoming);
        clonedPhi.EraseFromParent();
        values[phi] = incoming;
      }

      predecessor.Terminator!.EraseFromParent();
      foreach (var inst in copy.Instructions.ToArray()) {
        copy.Remove(inst);
        predecessor.Append(inst);
      }
      function.RemoveBlock(copy);

      if (successor is not null)
        foreach (var phi in successor.Phis) {
          var incoming = phi.IncomingFrom(tail)!;
          phi.AddIncoming(values.GetValueOrDefault(incoming, incoming), predecessor);
        }
    }

    if (successor is not null)
      foreach (var phi in successor.Phis)
        phi.RemoveIncoming(tail);
    function.RemoveBlock(tail);
  }
}
