namespace PowerBasic.Compiler.Emit;

/// <summary>O0371 — pack the explicitly observed steady-state working set of the linked image.</summary>
internal static class SteadyStateCodeClustering {

  internal static List<PbuFile> Rewrite(List<PbuFile> baseline, PostLinkProfile profile) {
    if (profile.SteadyStateBlockCounts.Count == 0)
      return baseline;

    var candidate = new List<PbuFile>(baseline.Count);
    try {
      foreach (var unit in baseline) {
        var orders = Plan(unit, profile);
        candidate.Add(orders.Count == 0 ? unit : PostLinkLayoutRewriter.Rewrite(unit, orders));
      }
    } catch (LinkException) {
      // A speculative move may invalidate a retained reference into terminal bytes or a short branch.
      // Keep the already valid O0276 result instead of rejecting an otherwise linkable image.
      return baseline;
    }

    var before = Measure(baseline, profile);
    var after = Measure(candidate, profile);
    return after.CodeSize <= before.CodeSize && after.Footprint < before.Footprint ? candidate : baseline;
  }

  private static Dictionary<string, IReadOnlyList<int>> Plan(PbuFile unit, PostLinkProfile profile) {
    var orders = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
    foreach (var function in unit.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      var original = function.OrderBy(fragment => fragment.Offset).ToArray();
      if (original.Length < 3 || original[0].BlockId != 0)
        continue;

      // The entry is pinned. Stable partitioning retains the previous layout's order within each phase.
      var order = original.OrderBy(fragment => fragment.BlockId == 0 ? 0 : IsSteady(fragment, profile) ? 1 : 2)
        .Select(fragment => fragment.BlockId).ToArray();
      if (!order.SequenceEqual(original.Select(fragment => fragment.BlockId)))
        orders.Add(function.Key, order);
    }
    return orders;
  }

  private static bool IsSteady(PbuFragment fragment, PostLinkProfile profile)
    => profile.SteadyStateBlockCounts.GetValueOrDefault(new(fragment.Function, fragment.BlockId)) != 0;

  private static (ulong Footprint, ulong CodeSize) Measure(IEnumerable<PbuFile> units, PostLinkProfile profile) {
    var pages = new List<(ulong Start, ulong End)>();
    var pageSize = profile.SteadyStatePageSize;
    var codeBase = 0UL;
    var spanBytes = 0UL;
    foreach (var unit in units) {
      codeBase = AlignWord(codeBase);
      var hot = unit.Fragments.Where(fragment => fragment.Length != 0 && IsSteady(fragment, profile));
      if (pageSize == 0) {
        foreach (var function in hot.GroupBy(fragment => fragment.Function, StringComparer.Ordinal))
          spanBytes += function.Max(fragment => (ulong)fragment.Offset + fragment.Length)
            - function.Min(fragment => fragment.Offset);
      } else {
        foreach (var fragment in hot) {
          var start = codeBase + fragment.Offset;
          var end = start + fragment.Length;
          pages.Add((start / pageSize, (end - 1) / pageSize + 1));
        }
      }
      codeBase += (uint)unit.Code.Length;
    }
    return (pageSize == 0 ? spanBytes : CountPages(pages), AlignWord(codeBase));
  }

  private static ulong AlignWord(ulong offset) => (offset + 1) & ~1UL;

  private static ulong CountPages(List<(ulong Start, ulong End)> pages) {
    // Merge half-open page intervals instead of allocating one entry per page.
    var count = 0UL;
    var end = 0UL;
    foreach (var interval in pages.OrderBy(interval => interval.Start)) {
      if (interval.End <= end)
        continue;
      count += interval.End - Math.Max(interval.Start, end);
      end = interval.End;
    }
    return count;
  }
}
