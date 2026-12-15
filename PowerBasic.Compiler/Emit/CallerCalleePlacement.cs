namespace PowerBasic.Compiler.Emit;

/// <summary>O0386 — weighted adjacency of CFG and direct-call edges within a movable code region.</summary>
internal static class CallerCalleePlacement {

  internal static IReadOnlyList<PostLinkBlockId>? Plan(PbuFile unit, IReadOnlyList<PbuFragment> fragments,
      PostLinkProfile profile) {
    var original = fragments.Select(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId)).ToArray();
    var byId = fragments.ToDictionary(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId));
    var weights = new Dictionary<PostLinkEdgeId, ulong>();
    foreach (var (edge, count) in profile.CallCounts) {
      if (count == 0 || edge.Source.Function == edge.Target.Function || edge.Target.BlockId != 0
          || !byId.TryGetValue(edge.Source, out var caller) || !byId.TryGetValue(edge.Target, out var callee))
        continue;
      if (unit.RelativeFixups.Any(fixup => fixup.Kind == PbuRelativeFixupKind.Call
          && fixup.TargetOffset == callee.Offset && fixup.InstructionOffset >= caller.Offset
          && (ulong)fixup.InstructionOffset + fixup.EncodedLength <= (ulong)caller.Offset + caller.BodyLength))
        weights.Add(edge, count);
    }
    if (weights.Count == 0)
      return null;

    foreach (var (edge, count) in profile.EdgeCounts)
      if (count != 0 && edge.Source.Function == edge.Target.Function
          && byId.TryGetValue(edge.Source, out var source) && byId.ContainsKey(edge.Target)
          && source.Successors.Contains(edge.Target.BlockId))
        weights.Add(edge, count);

    var index = original.Select((id, i) => (Id: id, Index: i)).ToDictionary(item => item.Id, item => item.Index);
    var chains = original.ToDictionary(id => id, id => new List<PostLinkBlockId> { id });
    foreach (var (edge, _) in weights.OrderByDescending(item => item.Value)
        .ThenBy(item => index[item.Key.Source]).ThenBy(item => index[item.Key.Target])) {
      var from = chains[edge.Source];
      var to = chains[edge.Target];
      if (ReferenceEquals(from, to) || from[^1] != edge.Source || to[0] != edge.Target
          || to[0] == original[0])
        continue;
      from.AddRange(to);
      foreach (var id in to)
        chains[id] = from;
    }

    var candidate = original.Where(id => chains[id][0] == id).SelectMany(id => chains[id]).ToArray();
    return Score(candidate, weights) > Score(original, weights) ? candidate : null;
  }

  private static UInt128 Score(IReadOnlyList<PostLinkBlockId> order,
      IReadOnlyDictionary<PostLinkEdgeId, ulong> weights) {
    UInt128 score = 0;
    for (var index = 1; index < order.Count; ++index)
      score += weights.GetValueOrDefault(new(order[index - 1], order[index]));
    return score;
  }
}
