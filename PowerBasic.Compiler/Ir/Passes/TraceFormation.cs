namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0106: removes small reconvergences from single-entry traces without speculation.</summary>
public static class TraceFormation {

  private sealed record Candidate(IrBasicBlock Join, IReadOnlyList<IrBasicBlock> Predecessors,
    IReadOnlyList<IrBasicBlock> Exits, IReadOnlyList<IrInstruction> Escaping);

  /// <summary>Duplicates one eligible join, or returns zero without changing the function.</summary>
  public static int Run(IrFunction fn, int duplicationBudget) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentOutOfRangeException.ThrowIfNegative(duplicationBudget);
    if (duplicationBudget == 0 || fn.HasErrorHandler || fn.HasInlineAsm || fn.Entry is null)
      return 0;

    var dominators = IrDominators.Build(fn)!;
    var addressed = fn.AddressTakenBlocks();
    foreach (var join in fn.Blocks.ToArray()) {
      if (!dominators.IsReachable(join) || join.IsSourceEmptyLoopHeader || addressed.Contains(join))
        continue;
      if (Match(join, dominators, addressed, duplicationBudget) is not { } candidate)
        continue;
      Duplicate(fn, candidate);
      return 1;
    }
    return 0;
  }

  private static Candidate? Match(IrBasicBlock join, IrDominators dominators,
      IReadOnlySet<IrBasicBlock> addressed, int budget) {
    var predecessors = join.Predecessors.ToArray();
    // An unconditional edge has probability one. Starting each trace at its predecessor gives
    // it one entry, irrespective of how many paths can reach that predecessor.
    if (predecessors.Length < 2 || predecessors.Any(p => p.Terminator is not IrBr
        || !dominators.IsReachable(p) || dominators.Dominates(join, p)
        || p.IsSourceEmptyLoopHeader || addressed.Contains(p)))
      return null;
    if (join.Terminator is not (IrBr or IrRet or IrCondBr))
      return null;

    var exits = join.Successors.ToArray();
    if (exits.Length == 2 && ReferenceEquals(exits[0], exits[1]))
      return null; // phi incomings are predecessor-indexed, not parallel-edge-indexed

    var body = join.Instructions.Where(i => i is not IrPhi && !i.IsTerminator).ToArray();
    var extraCopies = predecessors.Length - 1;
    // Calls, allocas, indirect control flow and future instruction kinds require their own
    // cloning/profitability contract. No instruction is hoisted above an incoming edge.
    if (body.Length == 0 || body.Length > budget / extraCopies || body.Any(i => !IsSupported(i)))
      return null;

    var escaping = join.Instructions.Where(i => !i.Type.IsVoid && i.Users.Any(user =>
      !ReferenceEquals(user.Parent, join) && !IsBoundaryPhiUse(i, user, join, exits))).ToArray();
    if (escaping.Length > 0 && (exits.Length != 1 || addressed.Contains(exits[0])
        || exits[0].Predecessors.Count() != 1 || dominators.Dominates(exits[0], join)))
      return null;
    if (escaping.Length > budget - body.Length * extraCopies)
      return null;

    return new(join, predecessors, exits, escaping);
  }

  private static bool IsSupported(IrInstruction instruction)
    => instruction is IrBinary or IrCmp or IrCast or IrSelect or IrLoad or IrStore or IrGep or IrFarPtr or IrFNeg;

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
        for (var i = 0; i < copies.Length; ++i)
          phi.AddIncoming(copies[i].GetValueOrDefault(incoming, incoming), candidate.Predecessors[i]);
      }

    // A sole continuation dominates every ordinary external use of the original definition.
    // Merge there rather than letting an arm-local value escape its dominance region.
    foreach (var value in candidate.Escaping) {
      var phi = candidate.Exits[0].AppendPhi(new IrPhi(value.Type));
      for (var i = 0; i < copies.Length; ++i)
        phi.AddIncoming(copies[i][value], candidate.Predecessors[i]);
      value.ReplaceAllUsesWith(phi);
    }
    fn.RemoveBlock(join);
  }

  private static Dictionary<IrValue, IrValue> CopyInto(IrFunction fn, IrBasicBlock join, IrBasicBlock predecessor) {
    var values = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    var clone = IrCloner.Clone(fn, [join], values, "trace.")[join];

    // IrCloner preserves all phi edges by default. This copy has exactly one incoming context.
    foreach (var phi in join.Phis) {
      var incoming = phi.IncomingFrom(predecessor)!;
      var copiedPhi = (IrPhi)values[phi];
      copiedPhi.ReplaceAllUsesWith(incoming);
      copiedPhi.EraseFromParent();
      values[phi] = incoming;
    }

    predecessor.Terminator!.EraseFromParent();
    foreach (var instruction in clone.Instructions.ToArray()) {
      clone.Remove(instruction);
      predecessor.Append(instruction);
    }
    fn.RemoveBlock(clone);
    return values;
  }
}
