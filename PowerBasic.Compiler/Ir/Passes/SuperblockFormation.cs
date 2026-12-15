namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0390 — bounded forward trace duplication to isolate side entries in SSA.</summary>
public static class SuperblockFormation {

  private const int _MAX_INSTRUCTIONS = 16;
  private const int _MAX_BLOCKS = 4;

  /// <summary>Copies at most one trace suffix; returns one on success, otherwise zero.</summary>
  public static int Run(IrFunction fn) => Run(fn, requireInteriorSideEntry: false);

  /// <summary>Unprofiled SPEED policy: require a genuine multi-block trace with an interior side entry.</summary>
  public static int RunForSpeed(IrFunction fn) => Run(fn, requireInteriorSideEntry: true);

  private static int Run(IrFunction fn, bool requireInteriorSideEntry) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.Entry is null || fn.HasErrorHandler || fn.HasInlineAsm
        || fn.AllInstructions.Any(inst => inst is IrIndirectBr))
      return 0;

    var dominators = IrDominators.Build(fn)!;
    var addressed = fn.AddressTakenBlocks();
    foreach (var join in fn.Blocks.ToArray()) {
      if (!CanCopy(join, fn, dominators, addressed))
        continue;
      var predecessors = join.Predecessors.ToArray();
      if (predecessors.Length < 2)
        continue;
      foreach (var predecessor in predecessors) {
        if (predecessor.Terminator is not IrBr || predecessor.IsSourceEmptyLoopHeader)
          continue;
        var region = ForwardSuffix(fn, predecessor, join, dominators, addressed);
        while (region.Count > 0) {
          if ((!requireInteriorSideEntry || HasInteriorSideEntry(region))
              && TryPlan(region, dominators, out var escapes, out var mergeExit)) {
            Duplicate(fn, predecessor, region, escapes, mergeExit);
            return 1;
          }
          region.RemoveAt(region.Count - 1);
        }
      }
    }
    return 0;
  }

  // A single shared block can trade code size for no scheduling window at all. In the absence
  // of edge weights, only spend the production budget to remove a further entry into a trace.
  private static bool HasInteriorSideEntry(IReadOnlyList<IrBasicBlock> region) {
    for (var i = 1; i < region.Count; ++i)
      if (region[i].Predecessors.Any(pred => !ReferenceEquals(pred, region[i - 1])))
        return true;
    return false;
  }

  private static bool CanCopy(IrBasicBlock block, IrFunction fn, IrDominators dominators,
      IReadOnlySet<IrBasicBlock> addressed) {
    if (ReferenceEquals(block, fn.Entry) || addressed.Contains(block) || block.IsSourceEmptyLoopHeader
        || !dominators.IsReachable(block) || block.Terminator is not (IrBr or IrCondBr or IrRet))
      return false;
    if (block.Predecessors.Any(pred => !dominators.IsReachable(pred) || dominators.Dominates(block, pred))
        || block.Successors.Any(succ => dominators.Dominates(succ, block))
        || block.Successors.Count() != block.Successors.Distinct().Count())
      return false;

    // Allocation identity and opaque instructions are not ordinary duplicable SSA operations.
    return block.Instructions.All(inst =>
      inst is IrPhi or IrFNeg or IrBinary or IrCmp or IrCast or IrLoad or IrStore or IrGep
        or IrFarPtr or IrSelect or IrCall or IrRet or IrBr or IrCondBr
      && inst.Operands.All(operand => operand is not IrBlockAddress));
  }

  private static List<IrBasicBlock> ForwardSuffix(IrFunction fn, IrBasicBlock predecessor,
      IrBasicBlock join, IrDominators dominators, IReadOnlySet<IrBasicBlock> addressed) {
    var region = new List<IrBasicBlock>();
    var remaining = _MAX_INSTRUCTIONS;
    var current = join;
    while (region.Count < _MAX_BLOCKS && current.Instructions.Count <= remaining
        && !ReferenceEquals(current, predecessor) && !region.Contains(current)
        && CanCopy(current, fn, dominators, addressed)) {
      region.Add(current);
      remaining -= current.Instructions.Count;
      if (current.Terminator is not IrBr next)
        break;
      current = next.Target;
    }
    return region;
  }

  private static bool TryPlan(IReadOnlyList<IrBasicBlock> region, IrDominators dominators,
      out List<IrInstruction> escapes, out IrBasicBlock? mergeExit) {
    escapes = [];
    mergeExit = null;
    var inside = new HashSet<IrBasicBlock>(region, ReferenceEqualityComparer.Instance);
    var tail = region[^1];
    // Internal edges must be precisely the forward chain; a conditional tail may only exit it.
    if (tail.Successors.Any(inside.Contains))
      return false;

    foreach (var block in region)
      foreach (var value in block.Instructions) {
        var escapesRegion = false;
        foreach (var user in value.Users)
          for (var i = 0; i < user.Operands.Count; ++i) {
            if (!ReferenceEquals(user.GetOperand(i), value) || user.Parent is not { } useBlock)
              continue;
            if (user is IrPhi phi) {
              if (inside.Contains(phi.IncomingBlocks[i]))
                continue;
              if (inside.Contains(useBlock))
                return false; // a side-entry phi operand must not depend on the copied suffix
            } else if (inside.Contains(useBlock))
              continue;
            escapesRegion = true;
          }
        if (escapesRegion)
          escapes.Add(value);
      }

    if (escapes.Count == 0)
      return true;
    if (region.Sum(block => block.Instructions.Count) + escapes.Count > _MAX_INSTRUCTIONS
        || tail.Terminator is not IrBr branch || branch.Target.Predecessors.Count() != 1)
      return false;
    var exit = branch.Target;
    if (!escapes.All(value => UsesDominatedByExit(value, inside, exit, dominators)))
      return false;
    mergeExit = exit;
    return true;
  }

  private static bool UsesDominatedByExit(IrInstruction value, IReadOnlySet<IrBasicBlock> inside,
      IrBasicBlock exit, IrDominators dominators) {
    foreach (var user in value.Users)
      for (var i = 0; i < user.Operands.Count; ++i) {
        if (!ReferenceEquals(user.GetOperand(i), value) || user.Parent is not { } block)
          continue;
        var use = user is IrPhi phi ? phi.IncomingBlocks[i] : block;
        if (!inside.Contains(use) && !dominators.Dominates(exit, use))
          return false;
      }
    return true;
  }

  private static void Duplicate(IrFunction fn, IrBasicBlock predecessor, IReadOnlyList<IrBasicBlock> region,
      IReadOnlyList<IrInstruction> escapes, IrBasicBlock? mergeExit) {
    var originalOrder = fn.Blocks.ToArray();
    var inside = new HashSet<IrBasicBlock>(region, ReferenceEqualityComparer.Instance);
    var copies = IrCloner.Clone(fn, region, new(ReferenceEqualityComparer.Instance),
      $"sb.{predecessor.ProfileId}.", out var values);

    // Every copied phi retains just the trace edge, not any of the original side entries.
    var incoming = predecessor;
    foreach (var block in region) {
      var copy = copies[block];
      foreach (var phi in copy.Phis)
        foreach (var from in phi.IncomingBlocks.Where(from => !ReferenceEquals(from, incoming)).ToArray())
          phi.RemoveIncoming(from);
      foreach (var successor in block.Successors.Where(successor => !inside.Contains(successor)))
        foreach (var phi in successor.Phis) {
          var value = phi.IncomingFrom(block)!;
          phi.AddIncoming(values.GetValueOrDefault(value, value), copy);
        }
      incoming = copy;
    }

    foreach (var phi in region[0].Phis)
      phi.RemoveIncoming(predecessor);
    ((IrBr)predecessor.Terminator!).Target = copies[region[0]];
    if (mergeExit is not null)
      RepairEscapes(region, copies, values, escapes, mergeExit, inside);

    // Keep the copied trace adjacent to its incoming block without moving the original blocks.
    var order = new List<IrBasicBlock>(fn.Blocks.Count);
    foreach (var block in originalOrder) {
      order.Add(block);
      if (ReferenceEquals(block, predecessor))
        order.AddRange(region.Select(source => copies[source]));
    }
    fn.ReorderBlocks(order);
  }

  private static void RepairEscapes(IReadOnlyList<IrBasicBlock> region,
      IReadOnlyDictionary<IrBasicBlock, IrBasicBlock> copies, IReadOnlyDictionary<IrValue, IrValue> values,
      IReadOnlyList<IrInstruction> escapes, IrBasicBlock exit, IReadOnlySet<IrBasicBlock> inside) {
    foreach (var original in escapes) {
      var merge = exit.AppendPhi(new IrPhi(original.Type) { FastMathFlags = original.FastMathFlags });
      merge.AddIncoming(original, region[^1]);
      merge.AddIncoming(values[original], copies[region[^1]]);
      foreach (var user in original.Users.ToArray()) {
        if (ReferenceEquals(user, merge) || user.Parent is not { } block || inside.Contains(block))
          continue;
        for (var i = 0; i < user.Operands.Count; ++i)
          if (ReferenceEquals(user.GetOperand(i), original)
              && (user is not IrPhi phi || !inside.Contains(phi.IncomingBlocks[i])))
            user.SetOperand(i, merge);
      }
    }
  }
}
