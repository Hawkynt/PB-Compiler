namespace PowerBasic.Compiler.Emit;

/// <summary>Page geometry supplied by a paged host, not inferred from the instruction set.</summary>
public sealed record PostLinkPageModel {

  public uint PageSize { get; }
  public uint CodePageOffset { get; }

  public PostLinkPageModel(uint pageSize, uint codePageOffset) {
    if (pageSize == 0 || (pageSize & (pageSize - 1)) != 0)
      throw new ArgumentOutOfRangeException(nameof(pageSize), "page size must be a positive power of two");
    if (codePageOffset >= pageSize)
      throw new ArgumentOutOfRangeException(nameof(codePageOffset), "code offset must lie within a page");

    this.PageSize = pageSize;
    this.CodePageOffset = codePageOffset;
  }
}

/// <summary>O0374 — reduce the sampled hot-page footprint using actual relaxed fragment lengths.</summary>
internal static class HotPagePacking {

  internal static void Run(List<PbuFile> units, PostLinkProfile profile, PostLinkPageModel model) {
    if (!profile.BlockCounts.Values.Any(count => count != 0))
      return;

    var cost = Measure(units, profile, model);
    for (var index = 0; index < units.Count; ++index) {
      var functions = units[index].Fragments.OrderBy(fragment => fragment.Offset)
        .Select(fragment => fragment.Function).Distinct(StringComparer.Ordinal).ToArray();
      foreach (var function in functions) {
        var original = units[index];
        var fragments = original.Fragments.Where(fragment => fragment.Function == function)
          .OrderBy(fragment => fragment.Offset).ToArray();
        if (fragments.Length < 2 || fragments[0].BlockId != 0)
          continue;

        var order = fragments.Skip(1)
          .OrderByDescending(fragment => Heat(fragment, profile))
          .Select(fragment => fragment.BlockId).Prepend(0).ToArray();
        if (order.SequenceEqual(fragments.Select(fragment => fragment.BlockId)))
          continue;

        PbuFile candidate;
        try {
          candidate = PostLinkLayoutRewriter.Rewrite(original,
            new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal) { [function] = order });
        } catch (LinkException) {
          // A retained transfer or address may prohibit this otherwise profitable permutation.
          continue;
        }

        units[index] = candidate;
        var candidateCost = Measure(units, profile, model);
        if (candidateCost < cost)
          cost = candidateCost;
        else
          units[index] = original;
      }
    }
  }

  private static ulong Heat(PbuFragment fragment, PostLinkProfile profile)
    => profile.BlockCounts.GetValueOrDefault(new(fragment.Function, fragment.BlockId));

  private static UInt128 Measure(IReadOnlyList<PbuFile> units, PostLinkProfile profile, PostLinkPageModel model) {
    var pageHeat = new Dictionary<ulong, ulong>();
    var codeBase = 0UL;
    foreach (var unit in units) {
      // Match the linker's unit alignment; the host offset is not part of this alignment.
      codeBase = (codeBase + 1) & ~1UL;
      foreach (var fragment in unit.Fragments) {
        var heat = Heat(fragment, profile);
        if (heat == 0 || fragment.Length == 0)
          continue;

        var start = codeBase + model.CodePageOffset + fragment.Offset;
        var firstPage = start / model.PageSize;
        var lastPage = (start + fragment.Length - 1) / model.PageSize;
        for (var page = firstPage; page <= lastPage; ++page)
          pageHeat[page] = Math.Max(pageHeat.GetValueOrDefault(page), heat);
      }
      codeBase += (uint)unit.Code.Length;
    }

    UInt128 result = 0;
    foreach (var heat in pageHeat.Values)
      result += heat;
    return result;
  }
}
