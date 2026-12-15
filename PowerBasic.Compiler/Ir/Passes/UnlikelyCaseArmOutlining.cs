using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0368: identify exclusively owned switch arms suitable for cold physical placement.</summary>
public static class UnlikelyCaseArmOutlining {

  private const int _MIN_CASE_DESTINATIONS = 4;
  private const ulong _COLD_RATIO = 10;

  /// <summary>
  /// Returns cold blocks without modifying the function, its profile or the dispatch.
  /// A complete observed edge profile takes precedence over static terminal-arm evidence.
  /// </summary>
  public static IReadOnlySet<IrBasicBlock> FindColdBlocks(IrFunction function, IrProfile? profile = null) {
    ArgumentNullException.ThrowIfNull(function);
    var cold = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    if (function.HasErrorHandler || function.HasInlineAsm || function.Entry is null
        || function.AllInstructions.Any(instruction => instruction is IrIndirectBr))
      return cold;

    var dispatches = function.AllInstructions.OfType<IrSwitch>()
      .Where(dispatch => dispatch.Cases.Select(item => item.Target).Distinct().Count()
        >= _MIN_CASE_DESTINATIONS).ToArray();
    if (dispatches.Length == 0)
      return cold;

    var dominators = IrDominators.Build(function)!;
    var addressTaken = function.AddressTakenBlocks();
    foreach (var dispatch in dispatches) {
      var source = dispatch.Parent!;
      if (!dominators.IsReachable(source))
        continue;

      var targets = dispatch.Successors.Distinct().ToArray();
      var regions = targets.Select(target => CollectArm(target, source, dominators, addressTaken)).ToArray();
      var counts = ReadCounts(function, source, targets, profile);
      var maximum = counts?.Max() ?? 0;
      var unlikely = new bool[targets.Length];
      for (var i = 0; i < targets.Length; ++i)
        unlikely[i] = maximum > 0 ? counts![i] <= maximum / _COLD_RATIO : IsTerminal(regions[i]);

      // Rarity is relative to another destination, not an absolute count or a particular CASE value.
      if (unlikely.All(value => value))
        continue;
      for (var i = 0; i < targets.Length; ++i)
        if (unlikely[i] && regions[i] is { } region)
          cold.UnionWith(region);
    }

    return cold;
  }

  private static HashSet<IrBasicBlock>? CollectArm(IrBasicBlock target, IrBasicBlock source,
      IrDominators dominators, HashSet<IrBasicBlock> addressTaken) {
    if (ReferenceEquals(target, source) || ReferenceEquals(target, source.Parent!.Entry)
        || !ReferenceEquals(dominators.ImmediateDominatorOf(target), source))
      return null;

    // Include all dominated descendants: moving only their entry would separate definitions from
    // uses and leave the bulk of a multi-block cold arm in the hot body.
    var region = new HashSet<IrBasicBlock>(
      dominators.ReversePostorder.Where(block => dominators.Dominates(target, block)),
      ReferenceEqualityComparer.Instance);
    if (region.Overlaps(addressTaken))
      return null;

    foreach (var block in region) {
      if (block.Terminator is null || block.Predecessors.Any(predecessor => !region.Contains(predecessor)
          && !(ReferenceEquals(block, target) && ReferenceEquals(predecessor, source))))
        return null;
      if (block.Instructions.Any(instruction => instruction.Users.Any(user =>
          user is not IrPhi && (user.Parent is null || !region.Contains(user.Parent)))))
        return null;
    }

    return region;
  }

  private static bool IsTerminal(HashSet<IrBasicBlock>? region)
    => region is not null
       && region.Any(block => block.Terminator is IrRet or IrUnreachable)
       && region.All(block => block.Successors.All(region.Contains));

  private static ulong[]? ReadCounts(IrFunction function, IrBasicBlock source,
      IReadOnlyList<IrBasicBlock> targets, IrProfile? profile) {
    if (profile is null || source.ProfileId is not { } sourceId)
      return null;

    var counts = new ulong[targets.Count];
    for (var i = 0; i < targets.Count; ++i)
      if (targets[i].ProfileId is not { } targetId
          || !profile.EdgeCounts.TryGetValue(new(function.Name, sourceId, targetId), out counts[i]))
        return null;

    return counts;
  }
}
