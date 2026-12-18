namespace PowerBasic.Compiler.Emit;

/// <summary>O0389: extends O0276 chaining to measured direct calls between routed procedures.</summary>
public static class CrossFunctionHotTraceLayout {

  public static PbuFile Rewrite(PbuFile unit, PostLinkProfile profile) => Rewrite(unit, profile, planLocal: true);

  /// <param name="planLocal">
  /// False when the linker already ran the intraprocedural O0276 family: a unit without a selected
  /// hot trace then stays exactly as placed, and an O0366-split unit is left alone.
  /// </param>
  internal static PbuFile Rewrite(PbuFile unit, PostLinkProfile profile, bool planLocal) {
    ArgumentNullException.ThrowIfNull(unit);
    ArgumentNullException.ThrowIfNull(profile);
    if (!planLocal && (unit.Foreign || PostLinkLayoutRewriter.HasSplitFunctions(unit)))
      return unit;
    PbuFile RewriteLocal(PbuFile source, PostLinkProfile local)
      => planLocal ? CrossFunctionHotTraceLayout.RewriteLocal(source, local) : source;

    var local = new PostLinkProfile();
    foreach (var (block, count) in profile.BlockCounts)
      local.AddBlockCount(block, count);
    foreach (var (edge, count) in profile.EdgeCounts)
      if (edge.Source.Function == edge.Target.Function)
        local.AddEdgeCount(edge.Source, edge.Target, count);

    var calls = CollectCalls(unit, profile);
    if (calls.Count == 0)
      return RewriteLocal(unit, local);

    // A PBU's opaque bytes and external unit bases are not movable fragments.
    var regions = GetRegions(unit);
    var regionOf = regions.SelectMany((region, index) => region.Select(fragment => (Id(fragment), index)))
      .ToDictionary(item => item.Item1, item => item.index);
    var selected = calls.Where(pair => regionOf[pair.Key.Source] == regionOf[pair.Key.Target])
      .ToDictionary(pair => pair.Key, pair => pair.Value);
    if (selected.Count == 0)
      return RewriteLocal(unit, local);

    // Existing O0276 controls use function-local integer IDs. Give each selected region a
    // temporary unique namespace and translate CFG targets, never changing their meaning.
    var map = CreateTraceIds(unit, regions, regionOf, selected);
    if (map.Count == 0)
      return RewriteLocal(unit, local);
    var normalized = Normalize(unit, map, selected);
    var weights = new PostLinkProfile();
    foreach (var (block, count) in profile.BlockCounts)
      weights.AddBlockCount(map.GetValueOrDefault(block, block), count);
    foreach (var (edge, count) in local.EdgeCounts)
      weights.AddEdgeCount(map.GetValueOrDefault(edge.Source, edge.Source),
        map.GetValueOrDefault(edge.Target, edge.Target), count);
    foreach (var (edge, count) in selected)
      if (map.ContainsKey(edge.Source))
        weights.AddEdgeCount(map[edge.Source], map[edge.Target], count);

    var layouts = PostLinkLayoutPlanner.Plan(normalized, weights);
    if (layouts.Count == 0)
      return RewriteLocal(unit, local);

    PbuFile rewritten;
    try {
      rewritten = PostLinkLayoutRewriter.Rewrite(normalized, layouts);
    } catch (LinkException error) when (error.Message.Contains("retained short", StringComparison.Ordinal)) {
      // No instruction expansion is possible inside a retained opaque body.
      return RewriteLocal(unit, local);
    }

    var originals = unit.Fragments.ToDictionary(fragment => map.GetValueOrDefault(Id(fragment), Id(fragment)));
    for (var index = 0; index < rewritten.Fragments.Count; ++index) {
      var fragment = rewritten.Fragments[index];
      rewritten.Fragments[index] = originals[Id(fragment)] with {
        Offset = fragment.Offset, Length = fragment.Length,
      };
    }
    return rewritten;
  }

  private static PbuFile RewriteLocal(PbuFile unit, PostLinkProfile profile)
    => PostLinkLayoutRewriter.Rewrite(unit, PostLinkLayoutPlanner.Plan(unit, profile));

  private static PostLinkBlockId Id(PbuFragment fragment) => new(fragment.Function, fragment.BlockId);

  private static Dictionary<PostLinkEdgeId, ulong> CollectCalls(PbuFile unit, PostLinkProfile profile) {
    var fragments = unit.Fragments.ToDictionary(Id);
    var functions = unit.Fragments.Select(fragment => fragment.Function).ToHashSet(StringComparer.Ordinal);
    var result = new Dictionary<PostLinkEdgeId, ulong>();
    foreach (var (edge, count) in profile.EdgeCounts) {
      if (edge.Source.Function == edge.Target.Function
          || !functions.Contains(edge.Source.Function) || !functions.Contains(edge.Target.Function))
        continue;
      if (!fragments.TryGetValue(edge.Source, out var from)
          || !fragments.TryGetValue(edge.Target, out var to)
          || to.BlockId != 0
          || !unit.RelativeFixups.Any(fixup => fixup.Kind == PbuRelativeFixupKind.Call
            && fixup.EncodedLength == 3 && fixup.TargetOffset == to.Offset
            && fixup.InstructionOffset >= from.Offset
            && (ulong)fixup.InstructionOffset + fixup.EncodedLength <= (ulong)from.Offset + from.BodyLength))
        throw new LinkException($"stale post-link profile edge {edge.Source} -> {edge.Target}");
      if (count != 0)
        result.Add(edge, count);
    }
    return result;
  }

  private static List<List<PbuFragment>> GetRegions(PbuFile unit) {
    var regions = new List<List<PbuFragment>>();
    foreach (var fragment in unit.Fragments.OrderBy(fragment => fragment.Offset)) {
      if (regions.Count == 0
          || (ulong)regions[^1][^1].Offset + regions[^1][^1].Length != fragment.Offset)
        regions.Add([]);
      regions[^1].Add(fragment);
    }
    return regions;
  }

  private static Dictionary<PostLinkBlockId, PostLinkBlockId> CreateTraceIds(PbuFile unit,
      IReadOnlyList<List<PbuFragment>> regions, IReadOnlyDictionary<PostLinkBlockId, int> regionOf,
      IReadOnlyDictionary<PostLinkEdgeId, ulong> calls) {
    var map = new Dictionary<PostLinkBlockId, PostLinkBlockId>();
    var names = unit.Fragments.Select(fragment => fragment.Function).ToHashSet(StringComparer.Ordinal);
    foreach (var regionIndex in calls.Keys.Select(edge => regionOf[edge.Source]).Distinct().Order()) {
      var region = regions[regionIndex];
      var functions = region.GroupBy(fragment => fragment.Function, StringComparer.Ordinal);
      // Do not hide malformed/split function metadata from the existing region validator.
      if (functions.Any(function => function.First().BlockId != 0
          || function.Count() != unit.Fragments.Count(fragment => fragment.Function == function.Key)
          || Enumerable.Zip(function, function.Skip(1)).Any(pair =>
            (ulong)pair.First.Offset + pair.First.Length != pair.Second.Offset)))
        continue;
      var name = $"<hot-trace:{regionIndex}>";
      while (!names.Add(name))
        name += "_";
      for (var index = 0; index < region.Count; ++index)
        map.Add(Id(region[index]), new(name, index));
    }
    return map;
  }

  private static PbuFile Normalize(PbuFile unit, IReadOnlyDictionary<PostLinkBlockId, PostLinkBlockId> map,
      IReadOnlyDictionary<PostLinkEdgeId, ulong> calls) {
    var result = new PbuFile {
      Name = unit.Name, CpuFlags = unit.CpuFlags, Foreign = unit.Foreign,
      Code = unit.Code, Data = unit.Data, BssSize = unit.BssSize,
    };
    result.Exports.AddRange(unit.Exports);
    result.Imports.AddRange(unit.Imports);
    result.Commons.AddRange(unit.Commons);
    result.FarSegments.AddRange(unit.FarSegments);
    result.Fixups.AddRange(unit.Fixups);
    result.RelativeFixups.AddRange(unit.RelativeFixups);

    foreach (var fragment in unit.Fragments) {
      var original = Id(fragment);
      if (!map.TryGetValue(original, out var id)) {
        result.Fragments.Add(fragment);
        continue;
      }
      int Target(int blockId) => blockId < 0 ? blockId : map[new(fragment.Function, blockId)].BlockId;
      // Calls contribute adjacency weights only. The semantic terminal still targets its
      // original local CFG successor, so CALL and its continuation are preserved.
      var successors = fragment.Successors.Select(Target).Concat(calls.Keys
        .Where(edge => edge.Source == original).Select(edge => map[edge.Target].BlockId)).Distinct().ToArray();
      result.Fragments.Add(fragment with {
        Function = id.Function, BlockId = id.BlockId,
        PrimaryTargetBlockId = Target(fragment.PrimaryTargetBlockId),
        SecondaryTargetBlockId = Target(fragment.SecondaryTargetBlockId),
        Successors = successors,
      });
    }
    return result;
  }
}
