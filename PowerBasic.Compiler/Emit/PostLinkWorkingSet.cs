namespace PowerBasic.Compiler.Emit;

/// <summary>One workload's code-page union and DOS execution-cost proxies.</summary>
public readonly record struct PostLinkWorkingSetMetrics(ulong PagesTouched, UInt128 FetchedCodeBytes,
  UInt128 TakenTransfers);

/// <summary>O0375: evaluate observed fragments at their actual linked offsets.</summary>
public static class PostLinkWorkingSet {

  public const uint DefaultPageSize = 4096;

  /// <summary>
  /// Counts image-relative pages, weighted emitted bytes and non-fallthrough CFG edges.
  /// Byte estimates use explicit block counts; edge-only observations still contribute pages.
  /// </summary>
  public static PostLinkWorkingSetMetrics Measure(IEnumerable<LinkedFragment> fragments,
      PostLinkProfile profile, uint pageSize = DefaultPageSize) {
    ArgumentNullException.ThrowIfNull(fragments);
    ArgumentNullException.ThrowIfNull(profile);
    ArgumentOutOfRangeException.ThrowIfZero(pageSize);

    var observed = GetObservedBlocks(profile);
    var ordered = fragments.OrderBy(fragment => fragment.Offset).ToArray();
    ulong pages = 0;
    ulong coveredEnd = 0;
    UInt128 bytes = 0;
    UInt128 transfers = 0;
    for (var index = 0; index < ordered.Length; ++index) {
      var fragment = ordered[index];
      var id = new PostLinkBlockId(fragment.Function, fragment.BlockId);
      bytes += (UInt128)fragment.Length * profile.BlockCounts.GetValueOrDefault(id);
      if (fragment.Length != 0 && observed.Contains(id)) {
        var firstPage = (ulong)fragment.Offset / pageSize;
        var endPage = ((ulong)fragment.Offset + fragment.Length - 1) / pageSize + 1;
        if (endPage > coveredEnd) {
          pages += endPage - Math.Max(firstPage, coveredEnd);
          coveredEnd = endPage;
        }
      }

      var next = index + 1 < ordered.Length ? ordered[index + 1] : null;
      foreach (var successor in fragment.Successors.Distinct()) {
        if (next is not null && next.Unit == fragment.Unit && next.Function == fragment.Function
            && next.BlockId == successor && (ulong)fragment.Offset + fragment.Length == next.Offset)
          continue;
        transfers += profile.EdgeCounts.GetValueOrDefault(new(id, new(fragment.Function, successor)));
      }
    }
    return new(pages, bytes, transfers);
  }

  /// <summary>
  /// Compare rewritten layouts before final fixups, using the same code bases as the linker.
  /// <paramref name="planned"/> is the linker's already rewritten profile-guided layout, if any.
  /// </summary>
  internal static List<PbuFile> Minimize(IReadOnlyList<PbuFile> units, PostLinkProfile profile,
      IReadOnlyList<PbuFile>? planned = null) {
    var best = units.ToList();
    var bestPages = CountPages(best, profile);
    var chained = planned?.ToList() ?? units.Select(unit => PostLinkLayoutRewriter.Rewrite(unit,
      PostLinkLayoutPlanner.Plan(unit, profile))).ToList();
    var chainedPages = CountPages(chained, profile);
    // Keep O0276's existing weighted-fallthrough preference on equal page counts.
    if (chainedPages <= bestPages) {
      best = chained;
      bestPages = chainedPages;
    }

    var observed = GetObservedBlocks(profile);
    var packed = units.Select(unit => Pack(unit, observed)).ToList();
    var packedPages = CountPages(packed, profile);
    if (packedPages < bestPages) {
      best = packed.ToList();
      bestPages = packedPages;
    }

    // A unit can improve locality independently even if the combined candidate does not.
    for (var index = 0; index < units.Count; ++index) {
      if (ReferenceEquals(best[index], packed[index]))
        continue;
      var previous = best[index];
      best[index] = packed[index];
      var pages = CountPages(best, profile);
      if (pages < bestPages)
        bestPages = pages;
      else
        best[index] = previous;
    }
    return best;
  }

  private static HashSet<PostLinkBlockId> GetObservedBlocks(PostLinkProfile profile) {
    var observed = new HashSet<PostLinkBlockId>();
    foreach (var (block, count) in profile.BlockCounts)
      if (count != 0)
        observed.Add(block);
    foreach (var (edge, count) in profile.EdgeCounts) {
      if (count == 0)
        continue;
      observed.Add(edge.Source);
      observed.Add(edge.Target);
    }
    return observed;
  }

  private static PbuFile Pack(PbuFile unit, HashSet<PostLinkBlockId> observed) {
    var layouts = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
    foreach (var function in unit.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      var original = function.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId).ToArray();
      var candidate = original.OrderBy(block => block == 0 ? 0
        : observed.Contains(new(function.Key, block)) ? 1 : 2).ToArray();
      if (!candidate.SequenceEqual(original))
        layouts.Add(function.Key, candidate);
    }
    if (layouts.Count == 0)
      return unit;

    // A speculative order may not fit the 16-bit branch/fixup model. The original remains legal.
    try {
      return PostLinkLayoutRewriter.Rewrite(unit, layouts);
    } catch (LinkException) {
      return unit;
    }
  }

  private static ulong CountPages(IReadOnlyList<PbuFile> units, PostLinkProfile profile)
    => Measure(GetLinkedFragments(units), profile).PagesTouched;

  private static IEnumerable<LinkedFragment> GetLinkedFragments(IReadOnlyList<PbuFile> units) {
    var codeBase = 0u;
    foreach (var unit in units) {
      codeBase = checked(codeBase + 1) & ~1u;
      foreach (var fragment in unit.Fragments)
        yield return new(unit.Name, fragment.Function, fragment.BlockId, checked(codeBase + fragment.Offset),
          fragment.Length, fragment.Successors);
      codeBase = checked(codeBase + (uint)unit.Code.Length);
    }
  }
}
