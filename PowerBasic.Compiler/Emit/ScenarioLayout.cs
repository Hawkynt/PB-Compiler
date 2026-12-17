namespace PowerBasic.Compiler.Emit;

/// <summary>O0403: score legal physical layouts by the independently touched pages of each workload.</summary>
internal static class ScenarioLayout {

  internal static ScenarioLayoutReport Optimize(List<PbuFile> units, ScenarioLayoutProfile profile, uint pageSize) {
    var before = Measure(units, profile, pageSize);
    var cost = Cost(profile, before);
    for (var unitIndex = 0; unitIndex < units.Count; ++unitIndex)
      cost = OptimizeUnit(units, unitIndex, profile, pageSize, cost);

    var after = Measure(units, profile, pageSize);
    var results = profile.Scenarios.Select((scenario, index) =>
      new ScenarioLayoutResult(scenario.Name, scenario.Weight, before[index], after[index])).ToArray();
    return new(pageSize, Cost(profile, before), Cost(profile, after), Array.AsReadOnly(results));
  }

  private static decimal OptimizeUnit(List<PbuFile> units, int unitIndex,
      ScenarioLayoutProfile profile, uint pageSize, decimal cost) {
    var source = units[unitIndex];
    var layouts = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
    foreach (var function in source.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)
        .OrderBy(group => group.Min(fragment => fragment.Offset))) {
      var order = function.OrderBy(fragment => fragment.Offset).Select(fragment => fragment.BlockId).ToArray();
      if (order.Length < 3 || order[0] != 0)
        continue;
      if (!profile.Scenarios.Any(scenario => order.Any(block => IsTouched(scenario, function.Key, block))))
        continue;

      var bestUnit = units[unitIndex];
      IReadOnlyList<int>? bestOrder = null;
      foreach (var candidate in Candidates(function.Key, order, profile)) {
        if (candidate.SequenceEqual(order))
          continue;
        layouts[function.Key] = candidate;
        PbuFile rewritten;
        try {
          // Always rewrite from the original unit; previously accepted function orders remain fixed.
          rewritten = PostLinkLayoutRewriter.Rewrite(source, layouts);
        } catch (LinkException) {
          continue; // An unrepresentable branch or fixup is not a legal candidate.
        }

        units[unitIndex] = rewritten;
        var candidateCost = Cost(profile, Measure(units, profile, pageSize));
        if (candidateCost >= cost)
          continue;
        cost = candidateCost;
        bestOrder = candidate;
        bestUnit = rewritten;
      }
      units[unitIndex] = bestUnit;
      if (bestOrder is null)
        layouts.Remove(function.Key);
      else
        layouts[function.Key] = bestOrder;
    }
    return cost;
  }

  private static IEnumerable<int[]> Candidates(string function, int[] order, ScenarioLayoutProfile profile) {
    // Stable ordering retains the original relative order of equally hot blocks.
    foreach (var scenario in profile.Scenarios)
      yield return [0, .. order.Skip(1).OrderByDescending(block => IsTouched(scenario, function, block))];

    yield return [0, .. order.Skip(1).OrderByDescending(block =>
      profile.Scenarios.Sum(scenario => IsTouched(scenario, function, block) ? (decimal)scenario.Weight : 0m))];

    for (var index = 1; index < order.Length - 1; ++index) {
      var swapped = (int[])order.Clone();
      (swapped[index], swapped[index + 1]) = (swapped[index + 1], swapped[index]);
      yield return swapped;
    }
  }

  private static bool IsTouched(ScenarioLayoutScenario scenario, string function, int block)
    => scenario.Profile.BlockCounts.GetValueOrDefault(new(function, block)) != 0;

  private static int[] Measure(IReadOnlyList<PbuFile> units, ScenarioLayoutProfile profile, uint pageSize) {
    var pages = profile.Scenarios.Select(_ => new HashSet<ulong>()).ToArray();
    var codeBase = 0UL;
    foreach (var unit in units) {
      codeBase = (codeBase + 1) & ~1UL; // Same alignment as Linker.Link.
      foreach (var fragment in unit.Fragments) {
        if (fragment.Length == 0)
          continue;
        var firstPage = (codeBase + fragment.Offset) / pageSize;
        var lastPage = (codeBase + fragment.Offset + fragment.Length - 1) / pageSize;
        for (var index = 0; index < pages.Length; ++index) {
          if (!IsTouched(profile.Scenarios[index], fragment.Function, fragment.BlockId))
            continue;
          for (var page = firstPage; page <= lastPage; ++page)
            pages[index].Add(page);
        }
      }
      codeBase += (uint)unit.Code.Length;
    }
    return pages.Select(set => set.Count).ToArray();
  }

  private static decimal Cost(ScenarioLayoutProfile profile, IReadOnlyList<int> pages)
    => profile.Scenarios.Select((scenario, index) => (decimal)scenario.Weight * pages[index]).Sum();
}
