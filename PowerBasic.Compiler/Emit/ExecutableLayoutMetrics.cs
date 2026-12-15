namespace PowerBasic.Compiler.Emit;

/// <summary>Deterministic physical layout metrics, independent of executable semantics.</summary>
public sealed record ExecutableLayoutMeasurement(
  int HotPages,
  int HotCacheLines,
  int? StartupPages,
  decimal? WeightedAdjacencyRatio,
  decimal? WeightedBranchDistance,
  decimal HotToColdTransfers,
  decimal? WeightedFallthroughRatio,
  int MappedShortBranches,
  int MappedLongBranches,
  long KnownPaddingBytesInHotSpan);

public sealed record ExecutableLayoutLocalityEstimate(
  ulong EstimatedInstructionCacheMisses, ulong EstimatedInstructionTlbMisses);

public static class ExecutableLayoutMetrics {

  public static ExecutableLayoutMeasurement Replay(LinkedImage image, PostLinkProfile profile,
      PostLinkProfile? startup = null, int pageSize = 4096, int cacheLineSize = 64) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(profile);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cacheLineSize);

    var map = BuildMap(image);
    var hot = HotRanges(map, profile);
    var startupPages = startup == null ? (int?)null : CountGranules(HotRanges(map, startup), pageSize);
    if (startup != null)
      foreach (var (edge, count) in startup.EdgeCounts)
        if (count > 0)
          _ = ResolveEdge(map, edge);
    UInt128 total = 0, adjacent = 0, distance = 0, hotToCold = 0, fallthrough = 0;
    var hasCompleteTerminators = true;
    foreach (var (edge, count) in profile.EdgeCounts) {
      if (count == 0)
        continue;
      var (source, target) = ResolveEdge(map, edge);
      var gap = Math.Abs((long)source.Offset + source.Length - target.Offset);
      total += count;
      if (gap == 0)
        adjacent += count;
      distance += (UInt128)count * (ulong)gap;
      hasCompleteTerminators &= source.HasTerminatorMetadata;
      if (gap == 0 && edge.Source.Function == edge.Target.Function
          && source.FallthroughBlockId == edge.Target.BlockId)
        fallthrough += count;
      if (profile.BlockCounts.GetValueOrDefault(edge.Source) > 0
          && profile.BlockCounts.TryGetValue(edge.Target, out var targetCount) && targetCount == 0)
        hotToCold += count;
    }

    var branches = image.RelativeFixups.Where(fixup => fixup.Kind != PbuRelativeFixupKind.Call).ToArray();
    return new(CountGranules(hot, pageSize), CountGranules(hot, cacheLineSize), startupPages,
      Divide(adjacent, total), Divide(distance, total), (decimal)hotToCold,
      hasCompleteTerminators ? Divide(fallthrough, total) : null,
      branches.Count(fixup => fixup.EncodedLength == 2),
      branches.Count(fixup => fixup.EncodedLength != 2), CountPadding(image, hot));
  }

  /// <summary>Tests physical contiguity of complete, non-interleaved function ranges.</summary>
  public static bool AreAdjacent(LinkedImage image, string first, string second) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentException.ThrowIfNullOrWhiteSpace(first);
    ArgumentException.ThrowIfNullOrWhiteSpace(second);

    var map = BuildMap(image);
    var left = FunctionRange(map, first);
    var right = FunctionRange(map, second);
    return first != second && left.IsContiguous && right.IsContiguous
      && (left.End == right.Start || right.End == left.Start);
  }

  /// <summary>Tests a contiguous, explicitly cold function outside the profiled hot span.</summary>
  public static bool IsCold(LinkedImage image, PostLinkProfile profile, string function) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(profile);
    ArgumentException.ThrowIfNullOrWhiteSpace(function);

    var map = BuildMap(image);
    var blocks = map.Keys.Where(id => id.Function == function).ToArray();
    if (blocks.Length == 0)
      throw new InvalidDataException($"function {function} has no linked fragments");
    if (!blocks.All(id => profile.BlockCounts.TryGetValue(id, out var count) && count == 0))
      return false;
    var hot = HotRanges(map, profile);
    var range = FunctionRange(map, function);
    return hot.Length != 0 && range.IsContiguous
      && (range.End <= hot[0].Offset || range.Start >= (long)hot[^1].Offset + hot[^1].Length);
  }

  /// <summary>Replays ordered block visits in a fully associative, cold-start LRU model.</summary>
  public static ExecutableLayoutLocalityEstimate ReplayTrace(LinkedImage image,
      IEnumerable<PostLinkBlockId> trace, int pageSize, int cacheLineSize, int pageCapacity, int lineCapacity) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(trace);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cacheLineSize);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageCapacity);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineCapacity);

    var map = BuildMap(image);
    var pages = new Lru(pageCapacity);
    var lines = new Lru(lineCapacity);
    foreach (var id in trace) {
      var fragment = Resolve(map, id);
      pages.Visit(fragment, pageSize);
      lines.Visit(fragment, cacheLineSize);
    }
    return new(lines.Misses, pages.Misses);
  }

  private sealed class Lru(int capacity) {
    private readonly LinkedList<long> _order = new();
    private readonly Dictionary<long, LinkedListNode<long>> _resident = [];
    public ulong Misses { get; private set; }

    public void Visit(LinkedFragment fragment, int size) {
      var last = ((long)fragment.Offset + fragment.Length - 1) / size;
      for (var index = (long)fragment.Offset / size; index <= last; ++index) {
        if (this._resident.TryGetValue(index, out var node)) {
          this._order.Remove(node);
          this._order.AddLast(node);
          continue;
        }
        this.Misses = checked(this.Misses + 1);
        if (this._resident.Count == capacity) {
          this._resident.Remove(this._order.First!.Value);
          this._order.RemoveFirst();
        }
        this._resident.Add(index, this._order.AddLast(index));
      }
    }
  }

  private static long CountPadding(LinkedImage image, LinkedFragment[] hot) {
    if (hot.Length == 0)
      return 0;
    var start = (long)hot[0].Offset;
    var end = (long)hot[^1].Offset + hot[^1].Length;
    return image.KnownPadding.Sum(range => Math.Max(0,
      Math.Min(end, (long)range.Offset + range.Length) - Math.Max(start, range.Offset)));
  }

  private static Dictionary<PostLinkBlockId, LinkedFragment> BuildMap(LinkedImage image) {
    var map = new Dictionary<PostLinkBlockId, LinkedFragment>();
    ulong end = 0;
    foreach (var fragment in image.Fragments.OrderBy(fragment => fragment.Offset)) {
      var nextEnd = (ulong)fragment.Offset + fragment.Length;
      if (fragment.Length == 0 || fragment.Offset < end || nextEnd > (ulong)image.Code.Length)
        throw new InvalidDataException($"invalid linked range for {fragment.Function}#{fragment.BlockId}");
      if (!map.TryAdd(new(fragment.Function, fragment.BlockId), fragment))
        throw new InvalidDataException($"duplicate linked block {fragment.Function}#{fragment.BlockId}");
      end = nextEnd;
    }
    return map;
  }

  private static LinkedFragment Resolve(IReadOnlyDictionary<PostLinkBlockId, LinkedFragment> map, PostLinkBlockId id)
    => map.TryGetValue(id, out var fragment)
      ? fragment
      : throw new InvalidDataException($"profile references missing linked block {id}");

  private static (LinkedFragment Source, LinkedFragment Target) ResolveEdge(
      IReadOnlyDictionary<PostLinkBlockId, LinkedFragment> map, PostLinkEdgeId edge) {
    var source = Resolve(map, edge.Source);
    var target = Resolve(map, edge.Target);
    if (edge.Source.Function != edge.Target.Function || !source.Successors.Contains(edge.Target.BlockId))
      throw new InvalidDataException($"profile references missing CFG edge {edge.Source} -> {edge.Target}");
    return (source, target);
  }

  private static LinkedFragment[] HotRanges(IReadOnlyDictionary<PostLinkBlockId, LinkedFragment> map,
      PostLinkProfile profile)
    => profile.BlockCounts.Where(pair => pair.Value > 0).Select(pair => Resolve(map, pair.Key))
      .OrderBy(fragment => fragment.Offset).ToArray();

  private static int CountGranules(IEnumerable<LinkedFragment> fragments, int size) {
    long count = 0, previousEnd = -1;
    foreach (var fragment in fragments) {
      var first = (long)fragment.Offset / size;
      var last = ((long)fragment.Offset + fragment.Length - 1) / size;
      count += Math.Max(0, last - Math.Max(previousEnd, first - 1));
      previousEnd = Math.Max(previousEnd, last);
    }
    return checked((int)count);
  }

  private static decimal? Divide(UInt128 numerator, UInt128 denominator) {
    if (denominator == 0)
      return null;
    // Divide before converting: the weighted sum can exceed decimal's integer range.
    return (decimal)(numerator / denominator) + (decimal)(numerator % denominator) / (decimal)denominator;
  }

  private static (long Start, long End, bool IsContiguous) FunctionRange(
      IReadOnlyDictionary<PostLinkBlockId, LinkedFragment> map, string function) {
    var fragments = map.Values.Where(fragment => fragment.Function == function)
      .OrderBy(fragment => fragment.Offset).ToArray();
    if (fragments.Length == 0)
      throw new InvalidDataException($"function {function} has no linked fragments");
    var start = (long)fragments[0].Offset;
    var end = start;
    var isContiguous = true;
    foreach (var fragment in fragments) {
      isContiguous &= fragment.Offset == end;
      end = (long)fragment.Offset + fragment.Length;
    }
    return (start, end, isContiguous);
  }
}
