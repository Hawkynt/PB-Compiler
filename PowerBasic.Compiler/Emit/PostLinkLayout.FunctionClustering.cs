using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Emit;

public static partial class PostLinkLayoutRewriter {

  /// <summary>O0361: place complete procedures along weighted direct-call edges, without changing their bodies.</summary>
  public static PbuFile ClusterFunctions(PbuFile source, IrProfile? profile = null) {
    ArgumentNullException.ThrowIfNull(source);
    if (source.Foreign || HasSplitFunctions(source))
      return source;
    return RewriteCore(source, new Dictionary<string, IReadOnlyList<int>>(),
      regions => PlanFunctionOrder(source, regions, profile));
  }

  private static FunctionRegion[] PlanFunctionOrder(PbuFile source, FunctionRegion[] original, IrProfile? profile) {
    if (original.Length < 3)
      return original;

    var calls = source.RelativeFixups
      .Where(fixup => fixup.Kind == PbuRelativeFixupKind.Call)
      .Select(fixup => (From: FindRegion(original, fixup.InstructionOffset),
        To: FindRegion(original, fixup.TargetOffset), Site: fixup.InstructionOffset, Target: fixup.TargetOffset))
      .Where(call => call.From >= 0 && call.To >= 0 && call.From != call.To
        && original[call.To].Start == call.Target)
      .ToArray();
    if (calls.Length == 0)
      return original;

    var observed = new Dictionary<(string From, string To), ulong>();
    if (profile is not null)
      foreach (var (key, count) in profile.CallCounts) {
        var pair = (key.CallerName, key.CalleeName);
        observed[pair] = AddCallWeight(observed.GetValueOrDefault(pair), count);
      }

    var depths = GetCallDepths(original.Length, calls.Select(call => (call.From, call.To)));
    var weights = new Dictionary<(int Left, int Right), ulong>();
    foreach (var group in calls.GroupBy(call => (call.From, call.To))) {
      var (from, to) = group.Key;
      if (!observed.TryGetValue((original[from].Name, original[to].Name), out var weight))
        foreach (var call in group)
          weight = AddCallWeight(weight, (ulong)(depths[from] + 1) << GetLoopDepth(original[from], call.Site));
      if (weight == 0)
        continue;
      var pair = SortPair(from, to);
      weights[pair] = AddCallWeight(weights.GetValueOrDefault(pair), weight);
    }

    var order = original.ToArray();
    for (var start = 0; start < original.Length;) {
      var end = start + 1;
      while (end < original.Length && original[end - 1].End == original[end].Start)
        ++end;
      if (end - start >= 3 && !HasCrossingShortTransfer(source, original, start, end)) {
        var candidate = MergeChains(start, end, weights);
        if (AdjacencyScore(candidate, weights) > AdjacencyScore(Enumerable.Range(start, end - start), weights))
          for (var index = 0; index < candidate.Length; ++index)
            order[start + index] = original[candidate[index]];
      }
      start = end;
    }
    return order;
  }

  private static int[] MergeChains(int start, int end, Dictionary<(int Left, int Right), ulong> weights) {
    var owners = Enumerable.Range(start, end - start).ToDictionary(index => index, index => new List<int> { index });
    foreach (var (edge, _) in weights
        .Where(item => item.Key.Left >= start && item.Key.Right < end)
        .OrderByDescending(item => item.Value).ThenBy(item => item.Key.Left).ThenBy(item => item.Key.Right)) {
      var left = owners[edge.Left];
      var right = owners[edge.Right];
      var a = edge.Left;
      var b = edge.Right;
      if (ReferenceEquals(left, right) || !IsEndpoint(left, a) || !IsEndpoint(right, b))
        continue;

      // The first procedure may have an opaque predecessor or be the image entry; never move it.
      if (right[0] == start) {
        (left, right) = (right, left);
        (a, b) = (b, a);
      }
      if (left[0] == start && left[^1] != a)
        continue;
      if (left[^1] != a)
        left.Reverse();
      if (right[0] != b)
        right.Reverse();
      left.AddRange(right);
      foreach (var member in right)
        owners[member] = left;
    }
    return owners.Values.Distinct()
      .OrderBy(chain => chain.Min()).SelectMany(chain => chain).ToArray();
  }

  private static bool IsEndpoint(List<int> chain, int member) => chain[0] == member || chain[^1] == member;

  private static UInt128 AdjacencyScore(IEnumerable<int> order, Dictionary<(int Left, int Right), ulong> weights) {
    UInt128 score = 0;
    var previous = -1;
    foreach (var member in order) {
      if (previous >= 0)
        score += weights.GetValueOrDefault(SortPair(previous, member));
      previous = member;
    }
    return score;
  }

  private static (int Left, int Right) SortPair(int a, int b) => a < b ? (a, b) : (b, a);

  private static ulong AddCallWeight(ulong left, ulong right)
    => ulong.MaxValue - left < right ? ulong.MaxValue : left + right;

  private static int FindRegion(FunctionRegion[] regions, uint offset) {
    var low = 0;
    var high = regions.Length - 1;
    while (low <= high) {
      var middle = low + ((high - low) >> 1);
      var region = regions[middle];
      if (offset < region.Start)
        high = middle - 1;
      else if (offset >= region.End)
        low = middle + 1;
      else
        return middle;
    }
    return -1;
  }

  private static bool HasCrossingShortTransfer(PbuFile source, FunctionRegion[] regions, int start, int end) {
    foreach (var fixup in source.RelativeFixups) {
      if (fixup.EncodedLength != 2)
        continue;
      var from = FindRegion(regions, fixup.InstructionOffset);
      var to = FindRegion(regions, fixup.TargetOffset);
      if (from != to && (from >= start && from < end || to >= start && to < end))
        return true;
    }
    return false;
  }

  private static int[] GetCallDepths(int count, IEnumerable<(int From, int To)> calls) {
    var outgoing = Enumerable.Range(0, count).Select(_ => new HashSet<int>()).ToArray();
    var incoming = new bool[count];
    foreach (var (from, to) in calls)
      if (outgoing[from].Add(to))
        incoming[to] = true;
    var depths = Enumerable.Repeat(-1, count).ToArray();
    var queue = new Queue<int>();
    for (var index = 0; index < count; ++index)
      if (!incoming[index]) {
        depths[index] = 0;
        queue.Enqueue(index);
      }
    while (queue.TryDequeue(out var from))
      foreach (var to in outgoing[from]) {
        if (depths[to] >= 0)
          continue;
        depths[to] = depths[from] + 1;
        queue.Enqueue(to);
      }
    return depths.Select(depth => Math.Max(depth, 0)).ToArray();
  }

  private static int GetLoopDepth(FunctionRegion region, uint site) {
    // Without an IR profile, backward CFG edges provide a conservative static nesting estimate.
    // Count each loop header once even when several latches branch back to it.
    var offsets = region.Fragments.ToDictionary(fragment => fragment.BlockId, fragment => fragment.Offset);
    var headers = new HashSet<int>();
    foreach (var fragment in region.Fragments)
      if (site < fragment.Offset + fragment.Length)
        foreach (var successor in fragment.Successors)
          if (offsets.TryGetValue(successor, out var target) && target <= site && target <= fragment.Offset)
            headers.Add(successor);
    return Math.Min(headers.Count, 20);
  }
}
