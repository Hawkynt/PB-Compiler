namespace PowerBasic.Compiler.Emit;

/// <summary>O0362 placement policy, independent of code bytes and relocations.</summary>
internal static class TemporalFunctionClustering {

  internal static int[] Plan(IReadOnlyList<PostLinkFunctionId> functions, PostLinkProfile profile) {
    var original = Enumerable.Range(0, functions.Count).ToArray();
    if (functions.Count < 3 || !HasMatchingWindow(functions, profile))
      return original;

    var remaining = original.Skip(1).ToList();
    var candidate = new int[original.Length]; // the first region stays pinned
    for (var position = 1; position < candidate.Length; ++position) {
      var previous = functions[candidate[position - 1]];
      var bestIndex = 0;
      var bestWeight = 0UL;
      for (var index = 0; index < remaining.Count; ++index) {
        var weight = profile.GetFunctionAffinity(previous, functions[remaining[index]]);
        if (weight <= bestWeight)
          continue;
        bestIndex = index;
        bestWeight = weight;
      }
      candidate[position] = remaining[bestIndex];
      remaining.RemoveAt(bestIndex);
    }

    return Score(candidate, functions, profile) > Score(original, functions, profile) ? candidate : original;
  }

  private static bool HasMatchingWindow(IReadOnlyList<PostLinkFunctionId> functions, PostLinkProfile profile) {
    for (var first = 0; first < functions.Count; ++first)
      for (var second = first + 1; second < functions.Count; ++second)
        if (profile.GetTemporalAffinity(functions[first], functions[second]) != 0)
          return true;
    return false;
  }

  private static UInt128 Score(IReadOnlyList<int> order, IReadOnlyList<PostLinkFunctionId> functions,
      PostLinkProfile profile) {
    UInt128 score = 0;
    for (var index = 1; index < order.Count; ++index)
      score += profile.GetFunctionAffinity(functions[order[index - 1]], functions[order[index]]);
    return score;
  }
}
