namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0106: removes small reconvergences from two single-entry traces without speculation.</summary>
public static class TraceFormation {

  private sealed record Candidate(IrBasicBlock Join, IrBasicBlock Left, IrBasicBlock Right,
    IrBasicBlock? Exit, IReadOnlyList<IrInstruction> Escaping);

  /// <summary>Duplicates one eligible join, or returns zero without changing the function.</summary>
  public static int Run(IrFunction fn, int duplicationBudget) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentOutOfRangeException.ThrowIfNegative(duplicationBudget);
    if (duplicationBudget == 0 || fn.HasErrorHandler || fn.HasInlineAsm || fn.Entry is null)
      return 0;

    var dominators = IrDominators.Build(fn)!;
    var addressed = fn.AddressTakenBlocks();
    foreach (var guard in fn.Blocks.ToArray()) {
      if (!dominators.IsReachable(guard) || guard.IsSourceEmptyLoopHeader || addressed.Contains(guard)
          || guard.Terminator is not IrCondBr branch || ReferenceEquals(branch.IfTrue, branch.IfFalse))
        continue;
      if (Match(guard, branch, dominators, addressed, duplicationBudget) is not { } candidate)
        continue;
      Duplicate(fn, candidate);
      return 1;
    }
    return 0;
  }

  private static Candidate? Match(IrBasicBlock guard, IrCondBr branch, IrDominators dominators,
      IReadOnlySet<IrBasicBlock> addressed, int budget) {
    var left = branch.IfTrue;
    var right = branch.IfFalse;
    if (!IsArm(left, guard, addressed) || !IsArm(right, guard, addressed)
        || left.Terminator is not IrBr leftBranch || right.Terminator is not IrBr rightBranch
        || !ReferenceEquals(leftBranch.Target, rightBranch.Target))
      return null;

    var join = leftBranch.Target;
    if (ReferenceEquals(join, guard) || join.IsSourceEmptyLoopHeader || addressed.Contains(join)
        || dominators.Dominates(join, left) || dominators.Dominates(join, right)
        || join.Predecessors.Count() != 2 || join.Terminator is not (IrBr or IrRet))
      return null;

    var body = join.Instructions.Where(i => i is not IrPhi && !i.IsTerminator).ToArray();
    // Calls, allocas, indirect control flow and future instruction kinds require their own
    // cloning/profitability contract. No instruction is hoisted above either incoming edge.
    if (body.Length == 0 || body.Length > budget || body.Any(i => !IsSupported(i)))
      return null;

    var exit = (join.Terminator as IrBr)?.Target;
    var escaping = join.Instructions.Where(i => !i.Type.IsVoid && i.Users.Any(user =>
      !ReferenceEquals(user.Parent, join) && !IsBoundaryPhiUse(i, user, join, exit))).ToArray();
    if (escaping.Length > 0 && (exit is null || addressed.Contains(exit)
        || exit.Predecessors.Count() != 1 || dominators.Dominates(exit, join)))
      return null;
    if (escaping.Length > budget - body.Length)
      return null;

    return new(join, left, right, exit, escaping);
  }

  private static bool IsArm(IrBasicBlock arm, IrBasicBlock guard, IReadOnlySet<IrBasicBlock> addressed)
    => !ReferenceEquals(arm, guard) && !arm.IsSourceEmptyLoopHeader && !addressed.Contains(arm)
      && arm.Predecessors.Count() == 1 && ReferenceEquals(arm.Predecessors.Single(), guard);

  private static bool IsSupported(IrInstruction instruction)
    => instruction is IrBinary or IrCmp or IrCast or IrSelect or IrLoad or IrStore or IrGep or IrFarPtr or IrFNeg;

  private static bool IsBoundaryPhiUse(IrValue value, IrInstruction user, IrBasicBlock join, IrBasicBlock? exit) {
    if (user is not IrPhi phi || !ReferenceEquals(phi.Parent, exit))
      return false;
    for (var i = 0; i < phi.IncomingBlocks.Count; ++i)
      if (ReferenceEquals(phi.GetOperand(i), value) && !ReferenceEquals(phi.IncomingBlocks[i], join))
        return false;
    return true;
  }

  private static void Duplicate(IrFunction fn, Candidate candidate) {
    var join = candidate.Join;
    var left = CopyInto(fn, join, candidate.Left);
    var right = CopyInto(fn, join, candidate.Right);

    if (candidate.Exit is { } exit) {
      foreach (var phi in exit.Phis.ToArray()) {
        var incoming = phi.IncomingFrom(join)!;
        phi.RemoveIncoming(join);
        phi.AddIncoming(left.GetValueOrDefault(incoming, incoming), candidate.Left);
        phi.AddIncoming(right.GetValueOrDefault(incoming, incoming), candidate.Right);
      }
      // A sole continuation dominates every ordinary external use of the original definition.
      // Merge there rather than letting an arm-local value escape its dominance region.
      foreach (var value in candidate.Escaping) {
        var phi = exit.AppendPhi(new IrPhi(value.Type));
        phi.AddIncoming(left[value], candidate.Left);
        phi.AddIncoming(right[value], candidate.Right);
        value.ReplaceAllUsesWith(phi);
      }
    }

    fn.RemoveBlock(join);
  }

  private static Dictionary<IrValue, IrValue> CopyInto(IrFunction fn, IrBasicBlock join, IrBasicBlock arm) {
    var values = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    var clone = IrCloner.Clone(fn, [join], values, "trace.")[join];

    // IrCloner preserves all phi edges by default. This copy has exactly one incoming context.
    foreach (var phi in join.Phis) {
      var incoming = phi.IncomingFrom(arm)!;
      var copiedPhi = (IrPhi)values[phi];
      copiedPhi.ReplaceAllUsesWith(incoming);
      copiedPhi.EraseFromParent();
      values[phi] = incoming;
    }

    arm.Terminator!.EraseFromParent();
    foreach (var instruction in clone.Instructions.ToArray()) {
      clone.Remove(instruction);
      arm.Append(instruction);
    }
    fn.RemoveBlock(clone);
    return values;
  }
}
