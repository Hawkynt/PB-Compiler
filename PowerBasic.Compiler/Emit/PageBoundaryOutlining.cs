namespace PowerBasic.Compiler.Emit;

/// <summary>O0400: outline interposed cold fragments only when the relaxed hot span gains a boundary.</summary>
internal static class PageBoundaryOutlining {

  private const ulong _COLD_DIVISOR = 16;

  internal static PbuFile Run(PbuFile unit, PostLinkProfile profile, uint unitBase, long maxLength) {
    if (unit.Code.Length == 0 || unitBase / profile.CodePageSize ==
        ((ulong)unitBase + (uint)unit.Code.Length - 1) / profile.CodePageSize)
      return unit;

    var functions = unit.Fragments
      .GroupBy(fragment => fragment.Function, StringComparer.Ordinal)
      .OrderBy(group => group.Min(fragment => fragment.Offset))
      .Select(group => group.Key)
      .ToArray();

    // Each accepted rewrite changes the address map for the following functions.
    foreach (var function in functions)
      unit = TryOutline(unit, profile, unitBase, maxLength, function);
    return unit;
  }

  private static PbuFile TryOutline(PbuFile unit, PostLinkProfile profile, uint unitBase, long maxLength,
      string function) {
    var fragments = unit.Fragments.Where(fragment => fragment.Function == function)
      .OrderBy(fragment => fragment.Offset).ToArray();
    if (fragments.Length < 3 || fragments[0].BlockId != 0 || fragments.Any(fragment => fragment.Length == 0))
      return unit;

    var counts = profile.BlockCounts;
    if (!counts.TryGetValue(new(function, 0), out var entryCount) || entryCount == 0
        || fragments.Any(fragment => !counts.ContainsKey(new(function, fragment.BlockId))))
      return unit;

    bool IsHot(PbuFragment fragment)
      => fragment.BlockId == 0 || counts[new(function, fragment.BlockId)] > entryCount / _COLD_DIVISOR;

    var hot = fragments.Where(IsHot).ToArray();
    var lastHot = Array.FindLastIndex(fragments, IsHot);
    var removed = fragments.Take(lastHot).Where(fragment => !IsHot(fragment)).ToArray();
    if (removed.Length == 0 || Fits(hot, unitBase, profile.CodePageSize))
      return unit;

    var order = hot.Concat(fragments.Where(fragment => !IsHot(fragment)))
      .Select(fragment => fragment.BlockId).ToArray();
    if (FallthroughWeight(function, order, profile) <
        FallthroughWeight(function, fragments.Select(fragment => fragment.BlockId).ToArray(), profile))
      return unit;

    PbuFile candidate;
    try {
      candidate = PostLinkLayoutRewriter.Rewrite(unit,
        new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal) { [function] = order });
    } catch (LinkException) {
      // A retained transfer or relocation may make this particular placement impossible.
      return unit;
    }

    var growth = (long)candidate.Code.Length - unit.Code.Length;
    var removedBytes = removed.Sum(fragment => (long)fragment.Length);
    if (growth > removedBytes || growth >= profile.CodePageSize || candidate.Code.Length > maxLength)
      return unit;

    var placedHot = candidate.Fragments.Where(fragment => fragment.Function == function && IsHot(fragment))
      .OrderBy(fragment => fragment.Offset).ToArray();
    return Fits(placedHot, unitBase, profile.CodePageSize) ? candidate : unit;
  }

  private static bool Fits(IReadOnlyList<PbuFragment> hot, uint unitBase, uint pageSize) {
    var first = (ulong)unitBase + hot[0].Offset;
    var last = (ulong)unitBase + hot[^1].Offset + hot[^1].Length - 1;
    return first / pageSize == last / pageSize;
  }

  private static UInt128 FallthroughWeight(string function, IReadOnlyList<int> order, PostLinkProfile profile) {
    UInt128 weight = 0;
    for (var index = 1; index < order.Count; ++index)
      weight += profile.EdgeCounts.GetValueOrDefault(new(new(function, order[index - 1]), new(function, order[index])));
    return weight;
  }
}
