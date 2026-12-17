namespace PowerBasic.Compiler.Emit;

/// <summary>Exact entry-first weighted adjacency maximization for bounded-size CFGs.</summary>
internal static class MaximumWeightedFallThrough {

  internal const int ExactBlockLimit = 12;

  // State (remaining, last) has optimal suffix score independent of the order of the prefix.
  // O(n² 2^n) time and O(n 2^n) space; the planner bounds n before calling.
  internal static List<int> FindOrder(IReadOnlyList<int> blocks,
      IReadOnlyDictionary<(int From, int To), ulong> weights) {
    var count = blocks.Count;
    var stateCount = 1 << count;
    var scores = new UInt128[stateCount, count];
    var choices = new int[stateCount, count];
    var entry = 0;
    for (var index = 0; index < count; ++index)
      if (blocks[index] == 0)
        entry = index;

    for (var remaining = 1; remaining < stateCount; ++remaining) {
      // Entry is already placed and last cannot also belong to the remaining set.
      if ((remaining & (1 << entry)) != 0)
        continue;
      for (var last = 0; last < count; ++last) {
        if ((remaining & (1 << last)) != 0)
          continue;
        var best = -1;
        UInt128 bestScore = 0;
        for (var next = 0; next < count; ++next) {
          var bit = 1 << next;
          if ((remaining & bit) == 0)
            continue;
          var score = (UInt128)weights.GetValueOrDefault((blocks[last], blocks[next]))
            + scores[remaining ^ bit, next];
          if (best >= 0 && score <= bestScore)
            continue;
          best = next;
          bestScore = score;
        }

        choices[remaining, last] = best;
        scores[remaining, last] = bestScore;
      }
    }

    var order = new List<int>(count) { blocks[entry] };
    var unplaced = (stateCount - 1) ^ (1 << entry);
    var current = entry;
    while (unplaced != 0) {
      current = choices[unplaced, current];
      order.Add(blocks[current]);
      unplaced ^= 1 << current;
    }

    return order;
  }
}
