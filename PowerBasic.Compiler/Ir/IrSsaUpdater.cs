namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Rejoins a logical SSA value after a CFG rewrite has provided equivalent definitions in
/// multiple blocks. Uses must be outside those defining blocks (phi operands are edge uses).
/// The caller supplies the reaching definitions and a dominator tree of the rewritten CFG.
/// </summary>
internal static class IrSsaUpdater {

  internal static void Rewrite(
      IrInstruction original,
      IReadOnlyDictionary<IrBasicBlock, IrValue> definitions,
      IReadOnlySet<IrBasicBlock> originalRegion,
      IrDominators dominators) {
    var uses = CollectUses(original, originalRegion);
    if (uses.Count == 0)
      return;

    var live = LiveIn(uses.Select(use => use.Block), definitions, dominators);
    var reaching = new Dictionary<IrBasicBlock, IrValue>(definitions, ReferenceEqualityComparer.Instance);
    var phis = PlacePhis(original, reaching, live, dominators);
    foreach (var (block, phi) in phis)
      foreach (var predecessor in block.Predecessors.Where(dominators.IsReachable).Distinct())
        phi.AddIncoming(FindDefinition(predecessor, reaching, dominators), predecessor);

    foreach (var (user, index, block) in uses)
      user.SetOperand(index, FindDefinition(block, reaching, dominators));
  }

  private static List<(IrInstruction User, int Index, IrBasicBlock Block)> CollectUses(
      IrInstruction original, IReadOnlySet<IrBasicBlock> originalRegion) {
    var uses = new List<(IrInstruction, int, IrBasicBlock)>();
    foreach (var user in original.Users.ToList()) {
      if (user.Parent is not { } block || originalRegion.Contains(block))
        continue;
      for (var i = 0; i < user.Operands.Count; ++i)
        if (ReferenceEquals(user.GetOperand(i), original))
          uses.Add((user, i, user is IrPhi phi ? phi.IncomingBlocks[i] : block));
    }
    return uses;
  }

  private static HashSet<IrBasicBlock> LiveIn(
      IEnumerable<IrBasicBlock> uses,
      IReadOnlyDictionary<IrBasicBlock, IrValue> definitions,
      IrDominators dominators) {
    var live = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrBasicBlock>(uses);
    while (pending.TryPop(out var block)) {
      if (definitions.ContainsKey(block) || !live.Add(block))
        continue;
      foreach (var predecessor in block.Predecessors.Where(dominators.IsReachable))
        pending.Push(predecessor);
    }
    return live;
  }

  private static Dictionary<IrBasicBlock, IrPhi> PlacePhis(
      IrInstruction original,
      Dictionary<IrBasicBlock, IrValue> reaching,
      IReadOnlySet<IrBasicBlock> live,
      IrDominators dominators) {
    var phis = new Dictionary<IrBasicBlock, IrPhi>(ReferenceEqualityComparer.Instance);
    var pending = new Queue<IrBasicBlock>(reaching.Keys);
    while (pending.TryDequeue(out var definition))
      foreach (var frontier in dominators.FrontierOf(definition)) {
        if (!live.Contains(frontier) || reaching.ContainsKey(frontier))
          continue;
        var phi = frontier.AppendPhi(new IrPhi(original.Type) { Name = original.Name });
        phis.Add(frontier, phi);
        reaching.Add(frontier, phi);
        pending.Enqueue(frontier);
      }
    return phis;
  }

  private static IrValue FindDefinition(
      IrBasicBlock block,
      IReadOnlyDictionary<IrBasicBlock, IrValue> reaching,
      IrDominators dominators) {
    while (true) {
      if (reaching.TryGetValue(block, out var value))
        return value;
      var parent = dominators.ImmediateDominatorOf(block);
      if (parent is null || ReferenceEquals(parent, block))
        throw new InvalidOperationException("SSA repair found a use without a reaching definition");
      block = parent;
    }
  }
}
