namespace PowerBasic.Compiler.Emit;

/// <summary>Stable identity of one linker-visible basic block.</summary>
public readonly record struct PostLinkBlockId(string Function, int BlockId) {
  public override string ToString() => $"{this.Function}#{this.BlockId}";
}

/// <summary>Stable identity of one directed linker-visible CFG edge.</summary>
public readonly record struct PostLinkEdgeId(PostLinkBlockId Source, PostLinkBlockId Target);

/// <summary>Stable identity of a linker-visible procedure, including its owning unit.</summary>
public readonly record struct PostLinkFunctionId(string Unit, string Function);

/// <summary>A return edge attributed to one internal relative CALL in its caller block.</summary>
public readonly record struct PostLinkReturnId(PostLinkBlockId Exit, PostLinkBlockId Caller, int CallOrdinal);

/// <summary>One sampled instruction pointer in the linked code image.</summary>
public readonly record struct PostLinkIpSample(uint Offset, ulong Count = 1);

/// <summary>
/// One final linked fragment. Offsets are relative to <see cref="LinkedImage.Code"/>; block IDs remain
/// function-local so a profile can be applied to a later link without depending on the old addresses.
/// </summary>
public sealed record LinkedFragment(
  string Unit,
  string Function,
  int BlockId,
  uint Offset,
  uint Length,
  IReadOnlyList<int> Successors) {
  /// <summary>Original CFG successors for profile attribution when physical tail sharing adds an edge.</summary>
  public IReadOnlyList<int>? ProfileSuccessors { get; init; }
  public bool HasTerminatorMetadata { get; init; }
  public int? FallthroughBlockId { get; init; }
}

/// <summary>Execution phase supplied by the collector, not inferred from aggregate heat.</summary>
public enum PostLinkPhase {
  Startup,
  SteadyState,
}

/// <summary>
/// Sample/profile data consumed by O0276. Counts use stable block identities rather than addresses;
/// address attribution is performed by <see cref="PostLinkSampleAttribution"/> against a linked map.
/// </summary>
public sealed class PostLinkProfile {

  private Dictionary<PostLinkBlockId, ulong> _blocks = [];
  private Dictionary<PostLinkEdgeId, ulong> _edges = [];

  /// <summary>
  /// A read-only view for intraprocedural passes: identical except that measured cross-procedure
  /// (O0389 direct-call) edges are omitted. Returns this profile when it has none.
  /// </summary>
  internal PostLinkProfile WithLocalEdgesOnly() {
    if (this._edges.Keys.All(edge => string.Equals(edge.Source.Function, edge.Target.Function, StringComparison.Ordinal)))
      return this;
    var view = (PostLinkProfile)this.MemberwiseClone();
    view._edges = this._edges
      .Where(item => string.Equals(item.Key.Source.Function, item.Key.Target.Function, StringComparison.Ordinal))
      .ToDictionary(item => item.Key, item => item.Value);
    return view;
  }
  private readonly Dictionary<string, PostLinkPhaseWindow> _phases = new(StringComparer.Ordinal);

  internal IEnumerable<PostLinkPhaseWindow> Phases => this._phases.Values;

  /// <summary>Records the distinct blocks observed during one explicitly marked execution phase.</summary>
  public void AddPhase(string name, ulong weight, IEnumerable<PostLinkBlockId> blocks) {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    ArgumentOutOfRangeException.ThrowIfZero(weight);
    ArgumentNullException.ThrowIfNull(blocks);
    if (this._phases.ContainsKey(name))
      throw new ArgumentException("phase names must be unique", nameof(name));
    var membership = blocks.ToHashSet();
    if (membership.Any(block => string.IsNullOrWhiteSpace(block.Function) || block.BlockId < 0))
      throw new ArgumentException("phase blocks must have a function name and nonnegative block ID", nameof(blocks));
    this._phases.Add(name, new(name, weight, membership));
  }

  private Dictionary<PostLinkBlockId, ulong> _startupBlocks = [];
  private Dictionary<PostLinkBlockId, ulong> _steadyStateBlocks = [];
  private readonly Dictionary<(PostLinkFunctionId, PostLinkFunctionId), ulong> _temporalAffinity = [];
  private readonly Dictionary<(PostLinkFunctionId, PostLinkFunctionId), ulong> _callAffinity = [];
  private readonly Dictionary<PostLinkEdgeId, ulong> _calls = [];

  private readonly Dictionary<PostLinkReturnId, ulong> _returns = [];

  public IReadOnlyDictionary<PostLinkReturnId, ulong> ReturnCounts => this._returns;

  public void AddReturnCount(PostLinkBlockId exit, PostLinkBlockId caller, int callOrdinal, ulong count) {
    ArgumentOutOfRangeException.ThrowIfNegative(callOrdinal);
    var edge = new PostLinkReturnId(exit, caller, callOrdinal);
    this._returns[edge] = SaturatingAdd(this._returns.GetValueOrDefault(edge), count);
  }

  /// <summary>
  /// Image-relative boundary size for O0400. DOS uses a 64 KiB segment, not virtual-memory pages;
  /// a paged, page-aligned host may explicitly supply its code-page size instead.
  /// </summary>
  public uint CodePageSize {
    get;
    init {
      ArgumentOutOfRangeException.ThrowIfZero(value);
      field = value;
    }
  } = 65536;

  private IReadOnlyDictionary<string, string>? _structure;

  internal IReadOnlyDictionary<string, string>? Structure { get => this._structure; init => this._structure = value; }

  /// <summary>
  /// O0404: a copy of this profile against <paramref name="structure"/>, keeping only block-keyed
  /// observations and edges accepted by the matcher. Procedure-level evidence is carried over.
  /// </summary>
  internal PostLinkProfile WithMatchedObservations(IReadOnlyDictionary<string, string> structure,
      Func<PostLinkBlockId, bool> isBlockMatched, Func<PostLinkEdgeId, bool> isEdgeMatched) {
    var view = (PostLinkProfile)this.MemberwiseClone();
    view._structure = structure;
    view._blocks = this._blocks.Where(item => isBlockMatched(item.Key)).ToDictionary(item => item.Key, item => item.Value);
    view._edges = this._edges.Where(item => isEdgeMatched(item.Key)).ToDictionary(item => item.Key, item => item.Value);
    view._startupBlocks = this._startupBlocks.Where(item => isBlockMatched(item.Key))
      .ToDictionary(item => item.Key, item => item.Value);
    view._steadyStateBlocks = this._steadyStateBlocks.Where(item => isBlockMatched(item.Key))
      .ToDictionary(item => item.Key, item => item.Value);
    return view;
  }

  public IReadOnlyDictionary<PostLinkBlockId, ulong> BlockCounts => this._blocks;
  public IReadOnlyDictionary<PostLinkEdgeId, ulong> EdgeCounts => this._edges;
  public IReadOnlyDictionary<PostLinkBlockId, ulong> StartupBlockCounts => this._startupBlocks;

  /// <summary>
  /// Records a phase observation and includes it in the aggregate block count. Steady-state
  /// observations share <see cref="SteadyStateBlockCounts"/> with O0371.
  /// </summary>
  public void AddPhaseBlockCount(PostLinkBlockId block, PostLinkPhase phase, ulong count) {
    var counts = phase switch {
      PostLinkPhase.Startup => this._startupBlocks,
      PostLinkPhase.SteadyState => this._steadyStateBlocks,
      _ => throw new ArgumentOutOfRangeException(nameof(phase)),
    };
    if (count == 0)
      return;
    counts[block] = SaturatingAdd(counts.GetValueOrDefault(block), count);
    this.AddBlockCount(block, count);
  }

  /// <summary>Positive observations collected during steady state, independently of aggregate counts.</summary>
  public IReadOnlyDictionary<PostLinkBlockId, ulong> SteadyStateBlockCounts => this._steadyStateBlocks;

  /// <summary>Code-image-relative page size for O0371; zero selects the real-mode byte-span objective.</summary>
  public uint SteadyStatePageSize { get; init; }

  /// <summary>Records phase-filtered block executions, saturating duplicates and ignoring zero counts.</summary>
  public void AddSteadyStateBlockCount(PostLinkBlockId block, ulong count) {
    if (count != 0)
      this._steadyStateBlocks[block] = SaturatingAdd(this._steadyStateBlocks.GetValueOrDefault(block), count);
  }
  public IReadOnlyDictionary<PostLinkEdgeId, ulong> CallCounts => this._calls;

  /// <summary>Records observed direct calls from a caller fragment to a callee entry.</summary>
  public void AddCallCount(PostLinkBlockId source, PostLinkBlockId target, ulong count) {
    var edge = new PostLinkEdgeId(source, target);
    this._calls[edge] = SaturatingAdd(this._calls.GetValueOrDefault(edge), count);
  }

  public void AddBlockCount(PostLinkBlockId block, ulong count)
    => this._blocks[block] = SaturatingAdd(this._blocks.GetValueOrDefault(block), count);

  public void AddEdgeCount(PostLinkBlockId source, PostLinkBlockId target, ulong count) {
    var edge = new PostLinkEdgeId(source, target);
    this._edges[edge] = SaturatingAdd(this._edges.GetValueOrDefault(edge), count);
  }

  /// <summary>Records one independent observation window; repeated function identities count once.</summary>
  public void AddFunctionWindow(IEnumerable<PostLinkFunctionId> functions) {
    ArgumentNullException.ThrowIfNull(functions);
    var distinct = functions.Distinct().ToArray();
    foreach (var function in distinct)
      ValidateFunction(function, nameof(functions));
    for (var first = 0; first < distinct.Length; ++first)
      for (var second = first + 1; second < distinct.Length; ++second) {
        var pair = Pair(distinct[first], distinct[second]);
        this._temporalAffinity[pair] = SaturatingAdd(this._temporalAffinity.GetValueOrDefault(pair), 1);
      }
  }

  /// <summary>Adds observed transitions to the symmetric call term of the placement objective.</summary>
  public void AddFunctionCallCount(PostLinkFunctionId caller, PostLinkFunctionId callee, ulong count) {
    ValidateFunction(caller, nameof(caller));
    ValidateFunction(callee, nameof(callee));
    if (caller == callee || count == 0)
      return;
    var pair = Pair(caller, callee);
    this._callAffinity[pair] = SaturatingAdd(this._callAffinity.GetValueOrDefault(pair), count);
  }

  internal bool HasTemporalAffinity => this._temporalAffinity.Count != 0;

  internal ulong GetTemporalAffinity(PostLinkFunctionId first, PostLinkFunctionId second)
    => this._temporalAffinity.GetValueOrDefault(Pair(first, second));

  internal ulong GetFunctionAffinity(PostLinkFunctionId first, PostLinkFunctionId second) {
    var pair = Pair(first, second);
    return SaturatingAdd(this._temporalAffinity.GetValueOrDefault(pair), this._callAffinity.GetValueOrDefault(pair));
  }

  private static void ValidateFunction(PostLinkFunctionId function, string paramName) {
    if (string.IsNullOrWhiteSpace(function.Unit) || string.IsNullOrWhiteSpace(function.Function))
      throw new ArgumentException("profile function identities require a unit and a procedure name", paramName);
  }

  private static (PostLinkFunctionId, PostLinkFunctionId) Pair(PostLinkFunctionId first, PostLinkFunctionId second) {
    var comparison = StringComparer.Ordinal.Compare(first.Unit, second.Unit);
    if (comparison == 0)
      comparison = StringComparer.Ordinal.Compare(first.Function, second.Function);
    return comparison <= 0 ? (first, second) : (second, first);
  }

  private static ulong SaturatingAdd(ulong left, ulong right)
    => ulong.MaxValue - left < right ? ulong.MaxValue : left + right;
}

/// <summary>
/// O0405 address attribution for point samples. Samples that hit opaque runtime/direct-emitter code
/// are intentionally ignored: there is no block identity to attach them to. For a sampled block with
/// one successor, flow conservation determines that edge exactly; for a branch, its observed outgoing
/// flow is initially distributed in proportion to sampled successor heat (equally when none was sampled).
/// Residual flow reconciliation then moves ambiguous estimates between successors to reduce observed
/// incoming discrepancies globally, without changing the source-side totals.
/// </summary>
public static class PostLinkSampleAttribution {

  public static PostLinkProfile Attribute(LinkedImage image, IEnumerable<PostLinkIpSample> samples) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(samples);

    var fragments = GetFragments(image);

    var profile = new PostLinkProfile { Structure = image.ProfileStructure };
    foreach (var sample in samples) {
      if (sample.Count == 0)
        continue;
      if (sample.Offset >= image.Code.Length)
        throw new ArgumentOutOfRangeException(nameof(samples), sample.Offset,
          "sample offset lies outside the linked code image");
      if (FindFragment(fragments, sample.Offset) is { } fragment
          && (profile.Structure is null || profile.Structure.ContainsKey(fragment.Function)))
        profile.AddBlockCount(new(fragment.Function, fragment.BlockId), sample.Count);
    }

    InferEdges(fragments, profile);
    return profile;
  }

  /// <summary>Attributes independent windows of sampled IPs without inferring temporal data from counts.</summary>
  public static PostLinkProfile AttributeWindows(LinkedImage image, IEnumerable<IEnumerable<uint>> windows) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(windows);
    var fragments = GetFragments(image);
    var profile = new PostLinkProfile();
    foreach (var window in windows) {
      ArgumentNullException.ThrowIfNull(window);
      var functions = new HashSet<PostLinkFunctionId>();
      foreach (var offset in window) {
        if (offset >= image.Code.Length)
          throw new ArgumentOutOfRangeException(nameof(windows), offset,
            "sample offset lies outside the linked code image");
        if (FindFragment(fragments, offset) is { } fragment)
          functions.Add(new(fragment.Unit, fragment.Function));
      }
      profile.AddFunctionWindow(functions);
    }
    return profile;
  }

  private static LinkedFragment[] GetFragments(LinkedImage image) {
    var fragments = image.Fragments.OrderBy(fragment => fragment.Offset).ToArray();
    for (var index = 0; index < fragments.Length; ++index) {
      var fragment = fragments[index];
      if ((ulong)fragment.Offset + fragment.Length > (ulong)image.Code.Length)
        throw new InvalidDataException("linked fragment map contains a range outside the code image");
      if (index > 0 && (ulong)fragments[index - 1].Offset + fragments[index - 1].Length > fragment.Offset)
        throw new InvalidDataException("linked fragment map contains overlapping ranges");
    }
    return fragments;
  }

  /// <summary>Attributes explicitly separated phases and combines their ordinary block/edge counts.</summary>
  public static PostLinkProfile AttributePhases(LinkedImage image, IEnumerable<PostLinkIpSample> startup,
      IEnumerable<PostLinkIpSample> steadyState) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(startup);
    ArgumentNullException.ThrowIfNull(steadyState);
    var result = new PostLinkProfile();
    AddPhase(Attribute(image, startup), PostLinkPhase.Startup);
    AddPhase(Attribute(image, steadyState), PostLinkPhase.SteadyState);
    return result;

    void AddPhase(PostLinkProfile phaseProfile, PostLinkPhase phase) {
      foreach (var (block, count) in phaseProfile.BlockCounts)
        result.AddPhaseBlockCount(block, phase, count);
      foreach (var (edge, count) in phaseProfile.EdgeCounts)
        result.AddEdgeCount(edge.Source, edge.Target, count);
    }
  }

  private static LinkedFragment? FindFragment(IReadOnlyList<LinkedFragment> fragments, uint offset) {
    var low = 0;
    var high = fragments.Count - 1;
    while (low <= high) {
      var middle = low + ((high - low) >> 1);
      var fragment = fragments[middle];
      if (offset < fragment.Offset) {
        high = middle - 1;
        continue;
      }
      if (offset >= fragment.Offset + fragment.Length) {
        low = middle + 1;
        continue;
      }
      return fragment;
    }
    return null;
  }

  private static void InferEdges(IReadOnlyList<LinkedFragment> fragments, PostLinkProfile profile) {
    foreach (var function in fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      if (profile.Structure is not null && !profile.Structure.ContainsKey(function.Key))
        continue;
      var blocks = function.ToArray();
      var byId = blocks.ToDictionary(fragment => fragment.BlockId);
      var edges = new Dictionary<(int Source, int Target), ulong>();
      foreach (var source in blocks) {
        var sourceId = new PostLinkBlockId(source.Function, source.BlockId);
        var count = profile.BlockCounts.GetValueOrDefault(sourceId);
        var successors = (source.ProfileSuccessors ?? source.Successors).Distinct().ToArray();
        if (count == 0 || successors.Length == 0)
          continue;
        foreach (var successor in successors)
          if (!byId.ContainsKey(successor))
            throw new InvalidDataException($"linked fragment {sourceId} names missing successor {successor}");

        if (successors.Length == 1) {
          edges.Add((source.BlockId, successors[0]), count);
          continue;
        }

        UInt128 successorHeat = 0;
        foreach (var successor in successors)
          successorHeat += profile.BlockCounts.GetValueOrDefault(new PostLinkBlockId(source.Function, successor));

        var remaining = count;
        for (var index = 0; index < successors.Length; ++index) {
          var successor = successors[index];
          ulong share;
          if (index == successors.Length - 1)
            share = remaining;
          else if (successorHeat == 0)
            share = count / (ulong)successors.Length;
          else {
            var heat = profile.BlockCounts.GetValueOrDefault(new PostLinkBlockId(source.Function, successor));
            share = (ulong)((UInt128)count * heat / successorHeat);
          }
          if (share > remaining)
            share = remaining;
          remaining -= share;
          if (share != 0)
            edges.Add((source.BlockId, successor), share);
        }
      }

      PostLinkFlowInference.Refine(blocks, profile, edges);
      foreach (var (edge, count) in edges)
        if (count != 0)
          profile.AddEdgeCount(new(function.Key, edge.Source), new(function.Key, edge.Target), count);
    }
  }
}

/// <summary>Execution-weighted eligible adjacency before and after placement, for a single function.</summary>
public readonly record struct PostLinkFallThroughStatistics(
  string Unit, string Function, UInt128 TotalWeight, UInt128 OriginalWeight, UInt128 SelectedWeight) {

  public double OriginalRatio => this.TotalWeight == 0 ? 0 : (double)this.OriginalWeight / (double)this.TotalWeight;
  public double SelectedRatio => this.TotalWeight == 0 ? 0 : (double)this.SelectedWeight / (double)this.TotalWeight;
}

/// <summary>Builds the profile-guided block orders consumed by the binary rewriter.</summary>
public static class PostLinkLayoutPlanner {

  public static IReadOnlyDictionary<string, IReadOnlyList<int>> Plan(PbuFile unit, PostLinkProfile profile)
    => Plan(unit, profile, out _);

  /// <summary>Plans strictly improving layouts and reports the objective for each fragment-aware function.</summary>
  public static IReadOnlyDictionary<string, IReadOnlyList<int>> Plan(PbuFile unit, PostLinkProfile profile,
      out IReadOnlyList<PostLinkFallThroughStatistics> statistics) {
    ArgumentNullException.ThrowIfNull(unit);
    ArgumentNullException.ThrowIfNull(profile);

    var result = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
    var reports = new List<PostLinkFallThroughStatistics>();
    statistics = reports.AsReadOnly();
    var islandWeights = new Dictionary<string, Dictionary<(int From, int To), ulong>>(StringComparer.Ordinal);
    foreach (var function in unit.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      var fragments = function.OrderBy(fragment => fragment.Offset).ToArray();
      var byId = fragments.ToDictionary(fragment => fragment.BlockId);
      foreach (var block in profile.StartupBlockCounts.Keys.Concat(profile.SteadyStateBlockCounts.Keys))
        if (string.Equals(block.Function, function.Key, StringComparison.Ordinal) && !byId.ContainsKey(block.BlockId))
          throw new LinkException($"stale post-link phase block {block}");
      if (!byId.ContainsKey(0))
        throw new LinkException($"fragment function {function.Key} has no entry block #0");

      var originalIndex = fragments
        .Select((fragment, index) => (fragment.BlockId, Index: index))
        .ToDictionary(item => item.BlockId, item => item.Index);
      var weights = new Dictionary<(int From, int To), ulong>();
      UInt128 totalWeight = 0;
      foreach (var (edge, count) in profile.EdgeCounts) {
        if (!string.Equals(edge.Source.Function, function.Key, StringComparison.Ordinal)
            && !string.Equals(edge.Target.Function, function.Key, StringComparison.Ordinal))
          continue;
        if (!string.Equals(edge.Source.Function, function.Key, StringComparison.Ordinal)
            || !string.Equals(edge.Target.Function, function.Key, StringComparison.Ordinal)
            || !byId.TryGetValue(edge.Source.BlockId, out var source)
            || !byId.ContainsKey(edge.Target.BlockId)
            || !source.Successors.Contains(edge.Target.BlockId))
          throw new LinkException($"stale post-link profile edge {edge.Source} -> {edge.Target}");
        totalWeight += count;
        // A preserved dispatch still transfers control explicitly even if its target is adjacent.
        // An O0389 call successor is not a terminal target but rewards adjacency alone.
        if (count != 0 && (source.Control == PbuFragmentControlKind.Unconditional
              && source.PrimaryTargetBlockId == edge.Target.BlockId
            || source.Control == PbuFragmentControlKind.Conditional
              && (source.PrimaryTargetBlockId == edge.Target.BlockId
                || source.SecondaryTargetBlockId == edge.Target.BlockId)
            || source.Control != PbuFragmentControlKind.Preserve
              && source.PrimaryTargetBlockId != edge.Target.BlockId
              && source.SecondaryTargetBlockId != edge.Target.BlockId))
          weights[(edge.Source.BlockId, edge.Target.BlockId)] = count;
      }
      if (PhaseAwareLayout.TryPlan(function.Key, fragments, byId, profile.Phases, out var phaseOrder)) {
        if (phaseOrder is not null)
          result.Add(function.Key, phaseOrder);
        continue;
      }
      var original = fragments.Select(fragment => fragment.BlockId).ToArray();
      var originalWeight = FallthroughWeight(original, weights);

      if (weights.Count == 0 || original.Length == 1) {
        reports.Add(new(unit.Name, function.Key, totalWeight, originalWeight, originalWeight));
        var startupOrder = ClusterStartup(function.Key, original, profile);
        if (!startupOrder.SequenceEqual(original))
          result.Add(function.Key, startupOrder);
        continue;
      }

      var lengths = fragments.ToDictionary(fragment => fragment.BlockId, fragment => fragment.Length);
      var originalScore = Score(original, weights, lengths);
      var chains = original.ToDictionary(block => block, block => new Chain(block));
      var chainOf = original.ToDictionary(block => block, block => chains[block]);

      foreach (var (edge, _) in weights
        .OrderByDescending(item => item.Value)
        .ThenBy(item => item.Key.From)
        .ThenBy(item => item.Key.To)) {
        var fromChain = chainOf[edge.From];
        var toChain = chainOf[edge.To];
        if (ReferenceEquals(fromChain, toChain)
            || fromChain.Blocks[^1] != edge.From
            || toChain.Blocks[0] != edge.To
            || toChain.Blocks.Contains(0))
          continue;
        fromChain.Blocks.AddRange(toChain.Blocks);
        foreach (var block in toChain.Blocks)
          chainOf[block] = fromChain;
        toChain.Active = false;
      }

      ulong Heat(Chain chain) {
        var heat = 0UL;
        foreach (var block in chain.Blocks) {
          heat = SaturatingAdd(heat, profile.BlockCounts.GetValueOrDefault(new(function.Key, block)));
          foreach (var (edge, count) in weights)
            if (edge.From == block || edge.To == block)
              heat = SaturatingAdd(heat, count);
        }
        return heat;
      }

      var entryChain = chainOf[0];
      var candidate = new List<int>(original.Length);
      candidate.AddRange(entryChain.Blocks);
      foreach (var chain in chains.Values
        .Where(chain => chain.Active && !ReferenceEquals(chain, entryChain))
        .OrderByDescending(Heat)
        .ThenBy(chain => originalIndex[chain.Blocks[0]]))
        candidate.AddRange(chain.Blocks);

      var candidateScore = Score(candidate, weights, lengths);
      if (original.Length <= MaximumWeightedFallThrough.ExactBlockLimit) {
        var optimal = MaximumWeightedFallThrough.FindOrder(original, weights);
        var optimalScore = Score(optimal, weights, lengths);
        if (optimalScore.Fallthrough > candidateScore.Fallthrough) {
          candidate = optimal;
          candidateScore = optimalScore;
        }
      }

      var best = candidateScore.IsBetterThan(originalScore) ? candidate : original.ToList();
      var bestScore = candidateScore.IsBetterThan(originalScore) ? candidateScore : originalScore;
      RefineOrder(best, ref bestScore, weights, lengths);
      var improves = bestScore.IsBetterThan(originalScore);
      var selected = improves ? (IReadOnlyList<int>)best : original;
      // O0370 then separates startup-only blocks while preserving the selected order within each group.
      var clustered = ClusterStartup(function.Key, selected, profile);
      if (!clustered.SequenceEqual(original)) {
        result.Add(function.Key, clustered);
        islandWeights.Add(function.Key, weights);
      }
      reports.Add(new(unit.Name, function.Key, totalWeight, originalWeight,
        improves ? bestScore.Fallthrough : originalWeight));
    }

    if (!unit.CpuFlags.HasFlag(PbuCpuFlags.Needs386))
      foreach (var (function, weights) in islandWeights)
        MinimizeIslands(unit, function, result, weights);
    return result;
  }

  private static void MinimizeIslands(PbuFile unit, string function,
      Dictionary<string, IReadOnlyList<int>> layouts, IReadOnlyDictionary<(int From, int To), ulong> weights) {
    var fragments = unit.Fragments.Where(fragment => fragment.Function == function).ToArray();
    var order = layouts[function];
    var weight = FallthroughWeight(order, weights);
    var score = PostLinkLayoutRewriter.MeasureBranchIslands(fragments, order);
    var remaining = 64;
    while (score.Count != 0 && remaining > 0) {
      var improved = false;
      foreach (var candidate in IslandMoves(order, score.Blocks)) {
        if (remaining-- == 0)
          break;
        if (FallthroughWeight(candidate, weights) < weight)
          continue;
        var measured = PostLinkLayoutRewriter.MeasureBranchIslands(fragments, candidate);
        if (measured.Count >= score.Count || measured.Length > score.Length)
          continue;

        // Validate against every currently selected function order, including retained relative fixups.
        layouts[function] = candidate;
        try {
          PostLinkLayoutRewriter.Rewrite(unit, layouts);
        } catch (LinkException) {
          layouts[function] = order;
          continue;
        }
        order = candidate;
        score = measured;
        weight = FallthroughWeight(order, weights);
        improved = true;
        break;
      }
      if (!improved)
        break;
    }
  }

  private static IEnumerable<int[]> IslandMoves(IReadOnlyList<int> order, IReadOnlyList<int> blocks) {
    foreach (var block in blocks) {
      if (block == 0)
        continue;
      var rest = order.Where(id => id != block).ToArray();
      for (var index = 1; index < order.Count; ++index) {
        if (order[index] == block)
          continue;
        var candidate = new int[order.Count];
        Array.Copy(rest, 0, candidate, 0, index);
        candidate[index] = block;
        Array.Copy(rest, index, candidate, index + 1, rest.Length - index);
        yield return candidate;
      }
    }
  }

  // O0370: only explicit phase evidence separates startup from the rest. The stable partition
  // retains the existing placement within either group and never moves the function entry.
  private static IReadOnlyList<int> ClusterStartup(string function, IReadOnlyList<int> order, PostLinkProfile profile) {
    if (!order.Any(block => profile.SteadyStateBlockCounts.GetValueOrDefault(new(function, block)) > 0))
      return order;

    bool IsStartupOnly(int block) => block != 0
      && profile.StartupBlockCounts.GetValueOrDefault(new(function, block)) > 0
      && profile.SteadyStateBlockCounts.GetValueOrDefault(new(function, block)) == 0;

    if (!order.Any(IsStartupOnly))
      return order;
    return [
      0,
      .. order.Where(IsStartupOnly),
      .. order.Where(block => block != 0 && !IsStartupOnly(block)),
    ];
  }

  // O0366 only classifies observed counts. A missing sample is not proof of coldness.
  internal static IReadOnlySet<PostLinkBlockId> PlanColdBlocks(PbuFile unit, PostLinkProfile profile) {
    var result = new HashSet<PostLinkBlockId>();
    foreach (var function in unit.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      if (!profile.BlockCounts.TryGetValue(new(function.Key, 0), out var entryCount) || entryCount == 0)
        continue;
      var cold = function
        .Where(fragment => fragment.BlockId != 0
          && profile.BlockCounts.TryGetValue(new(function.Key, fragment.BlockId), out var count)
          && count <= entryCount / 100)
        .Select(fragment => fragment.BlockId)
        .ToHashSet();
      if (!function.Any(fragment => !cold.Contains(fragment.BlockId) && fragment.Successors.Any(cold.Contains)))
        continue;
      foreach (var block in cold)
        result.Add(new(function.Key, block));
    }
    return result;
  }

  // Stable partition of an already planned region; counts are comparable within a procedure.
  internal static IReadOnlyList<PbuFragment>? PlanInterprocedural(
      IReadOnlyList<PbuFragment> fragments, PostLinkProfile profile) {
    var maximum = fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)
      .ToDictionary(group => group.Key, group => group.Max(fragment =>
        profile.BlockCounts.GetValueOrDefault(new(fragment.Function, fragment.BlockId))), StringComparer.Ordinal);
    bool IsHot(PbuFragment fragment) {
      var count = profile.BlockCounts.GetValueOrDefault(new(fragment.Function, fragment.BlockId));
      return count != 0 && (UInt128)count * 10 >= maximum[fragment.Function];
    }

    // The first physical address may also be reached from opaque startup code.
    var candidate = fragments.Take(1).Concat(fragments.Skip(1).Where(IsHot))
      .Concat(fragments.Skip(1).Where(fragment => !IsHot(fragment))).ToArray();
    return candidate.SequenceEqual(fragments) ? null : candidate;
  }

  /// <summary>
  /// O0381 weighted fragment-end-to-target distance in bytes over the actual linked layout.
  /// Only edges in the supplied image contribute; a mismatched edge within a present function is rejected.
  /// </summary>
  public static UInt128 MeasureWeightedBranchDistance(LinkedImage image, PostLinkProfile profile) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(profile);

    var byId = image.Fragments.ToDictionary(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId));
    var functions = image.Fragments.Select(fragment => fragment.Function).ToHashSet(StringComparer.Ordinal);
    UInt128 distance = 0;
    foreach (var (edge, count) in profile.EdgeCounts) {
      if (!functions.Contains(edge.Source.Function) && !functions.Contains(edge.Target.Function))
        continue;
      if (edge.Source.Function != edge.Target.Function
          || !byId.TryGetValue(edge.Source, out var source)
          || !byId.TryGetValue(edge.Target, out var target)
          || !source.Successors.Contains(target.BlockId))
        throw new LinkException($"stale post-link profile edge {edge.Source} -> {edge.Target}");
      distance += WeightedDistance((ulong)source.Offset + source.Length, target.Offset, count);
    }
    return distance;
  }

  private static LayoutScore Score(IReadOnlyList<int> order,
      IReadOnlyDictionary<(int From, int To), ulong> weights, IReadOnlyDictionary<int, uint> lengths) {
    var starts = new Dictionary<int, ulong>(order.Count);
    var cursor = 0UL;
    UInt128 fallthrough = 0;
    for (var index = 0; index < order.Count; ++index) {
      var block = order[index];
      starts.Add(block, cursor);
      cursor += lengths[block];
      if (index + 1 < order.Count)
        fallthrough += weights.GetValueOrDefault((block, order[index + 1]));
    }

    UInt128 distance = 0;
    foreach (var (edge, count) in weights)
      distance += WeightedDistance(starts[edge.From] + lengths[edge.From], starts[edge.To], count);
    return new(fallthrough, distance);
  }

  private static void RefineOrder(List<int> order, ref LayoutScore score,
      IReadOnlyDictionary<(int From, int To), ulong> weights, IReadOnlyDictionary<int, uint> lengths) {
    // Limit the extra O(blocks * edges) search to small functions; the greedy candidate still
    // receives the distance tie-break in larger ones. The entry block is never a swap operand.
    if (order.Count > 128)
      return;
    for (var index = 1; index + 1 < order.Count; ++index) {
      (order[index], order[index + 1]) = (order[index + 1], order[index]);
      var candidate = Score(order, weights, lengths);
      if (candidate.IsBetterThan(score))
        score = candidate;
      else
        (order[index], order[index + 1]) = (order[index + 1], order[index]);
    }
  }

  private static UInt128 WeightedDistance(ulong sourceEnd, ulong targetStart, ulong count)
    => (UInt128)(sourceEnd >= targetStart ? sourceEnd - targetStart : targetStart - sourceEnd) * count;

  private static UInt128 FallthroughWeight(IReadOnlyList<int> order,
      IReadOnlyDictionary<(int From, int To), ulong> weights) {
    UInt128 result = 0;
    for (var index = 0; index + 1 < order.Count; ++index)
      result += weights.GetValueOrDefault((order[index], order[index + 1]));
    return result;
  }

  private readonly record struct LayoutScore(UInt128 Fallthrough, UInt128 Distance) {
    public bool IsBetterThan(LayoutScore other)
      => this.Fallthrough > other.Fallthrough
        || this.Fallthrough == other.Fallthrough && this.Distance < other.Distance;
  }

  private static ulong SaturatingAdd(ulong left, ulong right)
    => ulong.MaxValue - left < right ? ulong.MaxValue : left + right;

  private sealed class Chain(int block) {
    public List<int> Blocks { get; } = [block];
    public bool Active { get; set; } = true;
  }
}

/// <summary>
/// O0360/O0382 linker-side fragment rewriter. It moves only code whose machine-block metadata is
/// complete, remaps every linker-visible code offset, rebuilds layout-dependent terminal control flow,
/// and then relaxes generated branches monotonically to the shortest valid 16-bit x86 spelling.
/// </summary>
public static partial class PostLinkLayoutRewriter {

  public static PbuFile Rewrite(PbuFile source, IReadOnlyDictionary<string, IReadOnlyList<int>> layouts)
    => RewriteCore(source, layouts, null);

  internal static PbuFile RewriteProfiled(PbuFile source, PostLinkProfile profile, bool allowSplit = true)
    => RewriteProfiled(source, profile, PostLinkLayoutPlanner.Plan(source, profile), allowSplit);

  /// <summary>Applies planned O0276 block orders, plus O0366 hot/cold splitting when allowed.</summary>
  internal static PbuFile RewriteProfiled(PbuFile source, PostLinkProfile profile,
      IReadOnlyDictionary<string, IReadOnlyList<int>> layouts, bool allowSplit = true) {
    // O0370 also permutes whole startup-only procedures, but only with explicit evidence for both phases.
    var hasPhaseEvidence = profile.StartupBlockCounts.Count != 0
      && profile.SteadyStateBlockCounts.Count != 0 && !source.Foreign;
    Func<FunctionRegion[], FunctionRegion[]>? startupPlan = hasPhaseEvidence
      ? regions => ClusterStartupFunctions(source, regions, profile)
      : null;
    if (!allowSplit)
      return RewriteCore(source, layouts, startupPlan);
    var coldBlocks = PostLinkLayoutPlanner.PlanColdBlocks(source, profile);
    if (coldBlocks.Count != 0)
      try {
        return RewriteCore(source, layouts, startupPlan, coldBlocks: coldBlocks);
      } catch (LinkException) {
        // The extra distance can invalidate a retained, non-terminal short branch or fixup.
        // Splitting is speculative; the ordinary O0276 policy remains the fallback.
      }
    return RewriteCore(source, layouts, startupPlan);
  }

  /// <summary>O0362: moves complete procedures without changing their internal block layout.</summary>
  public static PbuFile RewriteFunctions(PbuFile source, PostLinkProfile profile) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(profile);
    if (source.Foreign || !profile.HasTemporalAffinity || HasSplitFunctions(source))
      return source;
    return RewriteCore(source, new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal),
      regions => PlanFunctionRegions(source.Name, regions, profile), keepSourceOnShortOverflow: true);
  }

  /// <summary>O0399: rebuilds the named layouts, shortening each merged block to a jump into its survivor.</summary>
  internal static PbuFile Rewrite(PbuFile source, IReadOnlyDictionary<string, IReadOnlyList<int>> layouts,
      IReadOnlyDictionary<PostLinkBlockId, TailMerge> tailMerges)
    => RewriteCore(source, layouts, null, tailMerges: tailMerges);

  /// <summary>O0377: pads the named procedures' entries with NOPs, after clustering.</summary>
  internal static PbuFile Rewrite(PbuFile source, IReadOnlyDictionary<string, IReadOnlyList<int>> layouts,
      IReadOnlyDictionary<string, int> entryPadding)
    => RewriteCore(source, layouts, null, entryPadding: entryPadding);

  private static readonly IReadOnlySet<PostLinkBlockId> NoColdBlocks = new HashSet<PostLinkBlockId>();
  private static readonly IReadOnlyDictionary<string, int> NoEntryPadding = new Dictionary<string, int>();
  private static readonly IReadOnlyDictionary<PostLinkBlockId, TailMerge> NoTailMerges =
    new Dictionary<PostLinkBlockId, TailMerge>();

  /// <summary>
  /// Shared rewriter. <paramref name="planRegions"/> optionally permutes whole procedures into the
  /// original procedure slots (O0361/O0362); opaque gaps between slots stay where they are.
  /// <paramref name="coldBlocks"/> are moved behind the unit's last procedure (O0366).
  /// </summary>
  private static PbuFile RewriteCore(PbuFile source, IReadOnlyDictionary<string, IReadOnlyList<int>> layouts,
      Func<FunctionRegion[], FunctionRegion[]>? planRegions, bool keepSourceOnShortOverflow = false,
      IReadOnlySet<PostLinkBlockId>? coldBlocks = null, IReadOnlyDictionary<string, int>? entryPadding = null,
      IReadOnlyDictionary<PostLinkBlockId, TailMerge>? tailMerges = null) {
    coldBlocks ??= NoColdBlocks;
    entryPadding ??= NoEntryPadding;
    tailMerges ??= NoTailMerges;
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(layouts);
    if ((planRegions is null && layouts.Count == 0 && coldBlocks.Count == 0 && entryPadding.Count == 0)
        || source.Fragments.Count == 0)
      return source;

    var functionGroups = GetFunctionRegions(source);
    var requested = new Dictionary<string, IReadOnlyList<PbuFragment>>(StringComparer.Ordinal);
    foreach (var region in functionGroups) {
      var original = region.Fragments.Select(fragment => fragment.BlockId).ToArray();
      var isSplit = original.Any(block => coldBlocks.Contains(new(region.Name, block)));
      var isMerged = original.Any(block => tailMerges.ContainsKey(new(region.Name, block)));
      if (!layouts.TryGetValue(region.Name, out var order)) {
        if (!isSplit && !isMerged)
          continue;
        order = original;
      }
      ValidateOrder(region, order);
      var byId = region.Fragments.ToDictionary(fragment => fragment.BlockId);
      var candidate = order.Select(id => byId[id]).ToArray();
      if (isSplit || isMerged || !candidate.SequenceEqual(region.Fragments))
        requested.Add(region.Name, candidate);
    }
    var orderedRegions = planRegions is null ? functionGroups : planRegions(functionGroups);
    if (requested.Count == 0 && entryPadding.Count == 0 && orderedRegions.SequenceEqual(functionGroups))
      return source;

    var regions = new List<RegionPlacement>(functionGroups.Length);
    for (var index = 0; index < functionGroups.Length; ++index)
      regions.Add(new(functionGroups[index], orderedRegions[index],
        requested.GetValueOrDefault(orderedRegions[index].Name)));
    return RewriteRegions(source, regions, keepSourceOnShortOverflow, coldBlocks, entryPadding, tailMerges);
  }

  /// <summary>
  /// One output slot: <see cref="Slot"/> fixes where opaque gaps remain, <see cref="Region"/> is the
  /// code placed into it and <see cref="Order"/> optionally rebuilds its fragments in a new order.
  /// </summary>
  private readonly record struct RegionPlacement(FunctionRegion Slot, FunctionRegion Region,
      IReadOnlyList<PbuFragment>? Order) {
    public RegionPlacement(FunctionRegion region, IReadOnlyList<PbuFragment>? order) : this(region, region, order) { }
  }

  /// <summary>Clusters sampled hot blocks across adjacent procedures within one unit.</summary>
  public static PbuFile RewriteInterprocedural(PbuFile source, PostLinkProfile profile) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(profile);
    if (source.Foreign || profile.BlockCounts.Count == 0 || source.Fragments.Count == 0
        || HasSplitFunctions(source))
      return source;

    var regions = new List<RegionPlacement>();
    var run = new List<FunctionRegion>();
    void Flush() {
      if (run.Count > 1) {
        var fragments = run.SelectMany(region => region.Fragments).ToArray();
        var region = new FunctionRegion(run[0].Name, run[0].Start, run[^1].End, fragments);
        regions.Add(new(region, PostLinkLayoutPlanner.PlanInterprocedural(fragments, profile)));
      } else if (run.Count == 1)
        regions.Add(new(run[0], null));
      run.Clear();
    }

    foreach (var region in GetFunctionRegions(source)) {
      if (run.Count != 0 && run[^1].End != region.Start)
        Flush();
      // Empty bodies can acquire aliased addresses during relaxation; do not move those regions.
      if (region.Fragments.Any(fragment => fragment.BodyLength == 0)
          || !region.Fragments.Any(fragment =>
            profile.BlockCounts.GetValueOrDefault(new(fragment.Function, fragment.BlockId)) != 0)) {
        Flush();
        regions.Add(new(region, null));
        continue;
      }
      run.Add(region);
    }
    Flush();

    try {
      var candidate = RewriteRegions(source, regions, false);
      return candidate.Code.Length > 0x10000 ? source : candidate;
    } catch (LinkException) {
      // A retained transfer or relocation may no longer fit. The preceding layout is intact.
      return source;
    }
  }

  /// <summary>True once O0366 has moved cold blocks away, so procedures no longer occupy disjoint ranges.</summary>
  internal static bool HasSplitFunctions(PbuFile source) {
    foreach (var function in source.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      var ordered = function.OrderBy(fragment => fragment.Offset).ToArray();
      for (var index = 1; index < ordered.Length; ++index)
        if (ordered[index - 1].Offset + ordered[index - 1].Length != ordered[index].Offset)
          return true;
    }
    return false;
  }

  private static FunctionRegion[] GetFunctionRegions(PbuFile source) {
    var regions = source.Fragments
      .GroupBy(fragment => fragment.Function, StringComparer.Ordinal)
      .Select(group => FunctionRegion.Create(group.Key, group.ToArray()))
      .OrderBy(region => region.Start)
      .ToArray();
    for (var index = 1; index < regions.Length; ++index)
      if (regions[index - 1].End > regions[index].Start)
        throw new LinkException($"overlapping post-link fragment functions {regions[index - 1].Name} and {regions[index].Name}");
    return regions;
  }

  /// <summary>O0386: interleave complete fragments within contiguous same-unit code regions.</summary>
  internal static PbuFile RewriteCallPaths(PbuFile source, PostLinkProfile profile) {
    if (source.Fragments.Count == 0 || !profile.CallCounts.Values.Any(count => count != 0)
        || HasSplitFunctions(source))
      return source;
    var ids = source.Fragments.Select(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId)).ToHashSet();
    if (!profile.CallCounts.Any(item => item.Value != 0 && ids.Contains(item.Key.Source) && ids.Contains(item.Key.Target)))
      return source;

    var functions = GetFunctionRegions(source);
    var regions = new List<RegionPlacement>();
    for (var index = 0; index < functions.Length;) {
      var first = functions[index++];
      var end = first.End;
      var fragments = new List<PbuFragment>(first.Fragments);
      while (index < functions.Length && functions[index].Start == end) {
        var next = functions[index++];
        fragments.AddRange(next.Fragments);
        end = next.End;
      }
      var region = new FunctionRegion(first.Name, first.Start, end, fragments);
      IReadOnlyList<PbuFragment>? order = null;
      if (CallerCalleePlacement.Plan(source, fragments, profile) is { } planned) {
        var byId = fragments.ToDictionary(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId));
        order = planned.Select(id => byId[id]).ToArray();
      }
      regions.Add(new(region, order));
    }

    try {
      return RewriteRegions(source, regions, false);
    } catch (LinkException) {
      // A retained short transfer or other unrepresentable relocation may make a profitable
      // interprocedural order illegal. Keep the previously valid intraprocedural layout.
      return source;
    }
  }

  private static PbuFile RewriteRegions(PbuFile source, IReadOnlyList<RegionPlacement> regions,
      bool keepSourceOnShortOverflow, IReadOnlySet<PostLinkBlockId>? coldBlocks = null,
      IReadOnlyDictionary<string, int>? entryPadding = null,
      IReadOnlyDictionary<PostLinkBlockId, TailMerge>? tailMerges = null) {
    coldBlocks ??= NoColdBlocks;
    entryPadding ??= NoEntryPadding;
    tailMerges ??= NoTailMerges;
    if (entryPadding.Count == 0 && regions.All(item => item.Order is null && ReferenceEquals(item.Slot, item.Region)))
      return source;

    var (placement, rewrittenRegions) = CreatePlacement(source, regions, coldBlocks, entryPadding, tailMerges);
    var built = BuildPlacement(source, placement);
    if (coldBlocks.Count != 0 && built.Bytes.Length > 0x10000)
      throw new LinkException("hot/cold layout exceeds the 16-bit code model");

    var map = new OffsetMap((uint)source.Code.Length);
    foreach (var span in built.BodySpans)
      map.AddSpan(span.OldStart, span.Length, span.NewStart);
    foreach (var point in built.BlockStarts)
      map.AddPoint(point.OldOffset, point.NewOffset);
    map.SetNewEnd(checked((uint)built.Bytes.Length));
    var rewrittenFragments = built.Fragments.ToDictionary(fragment => (fragment.Function, fragment.BlockId));
    var rebuiltFunctions = regions
      .Where(item => item.Order is not null)
      .SelectMany(item => item.Order!)
      .Select(fragment => fragment.Function)
      .ToHashSet(StringComparer.Ordinal);

    // O0399 drops a merged block's duplicate suffix; its relocations now live only in the survivor.
    var removedTails = source.Fragments
      .Where(fragment => tailMerges.ContainsKey(new(fragment.Function, fragment.BlockId)))
      .Select(fragment => (Fragment: fragment,
        Prefix: tailMerges[new(fragment.Function, fragment.BlockId)].PrefixLength)).ToArray();
    bool IsRemovedTail(uint offset) => removedTails.Any(tail => offset >= tail.Fragment.Offset
      && offset - tail.Fragment.Offset >= tail.Prefix && offset - tail.Fragment.Offset < tail.Fragment.Length);

    return RemapImage(source, built.Bytes, map, rewrittenFragments, built.RelativeFixups, rewrittenRegions,
      IsRemovedTail, keepSourceOnShortOverflow, rebuiltFunctions);
  }

  /// <summary>
  /// Remaps every linker-visible code offset of <paramref name="source"/> into <paramref name="code"/>.
  /// A fragment of a function outside <paramref name="rebuiltFunctions"/> keeps its block and only
  /// moves; without that set, every fragment must have been rewritten.
  /// </summary>
  private static PbuFile RemapImage(PbuFile source, byte[] code, OffsetMap map,
      IReadOnlyDictionary<(string Function, int BlockId), PbuFragment> rewrittenFragments,
      IReadOnlyList<PbuRelativeFixup> generatedRelativeFixups,
      IReadOnlyList<(uint Start, uint End)> rewrittenRegions,
      Func<uint, bool>? isRemovedTail = null, bool keepSourceOnShortOverflow = false,
      IReadOnlySet<string>? rebuiltFunctions = null) {
    bool IsRemovedTail(uint offset) => isRemovedTail?.Invoke(offset) == true;
    var result = CloneShell(source, code);
    foreach (var export in source.Exports)
      result.Exports.Add(export with { CodeOffset = map.Map(export.CodeOffset, $"export {export.Name}") });

    foreach (var fixup in source.Fixups) {
      if (fixup.InData) {
        result.Fixups.Add(fixup);
        if (fixup.Kind == PbuFixupKind.NearCode) {
          var oldTarget = Read16(source.Data, checked((int)fixup.Offset));
          var newTarget = map.Map(oldTarget, $"data-site near-code fixup at {fixup.Offset:X4}");
          Patch16(result.Data, checked((int)fixup.Offset), CheckedWord(newTarget, "near-code target"));
        }
        continue;
      }

      if (IsRemovedTail(fixup.Offset))
        continue;
      var newOffset = map.Map(fixup.Offset, $"fixup site {fixup.Offset:X4}");
      result.Fixups.Add(fixup with { Offset = newOffset });
      if (fixup.Kind == PbuFixupKind.NearCode) {
        var oldTarget = Read16(source.Code, checked((int)fixup.Offset));
        var newTarget = map.Map(oldTarget, $"near-code target from {fixup.Offset:X4}");
        Patch16(result.Code, checked((int)newOffset), CheckedWord(newTarget, "near-code target"));
      }
    }

    foreach (var relative in source.RelativeFixups) {
      if (IsRemovedTail(relative.InstructionOffset)
          || IsReplacedTerminal(relative.InstructionOffset, source.Fragments, rewrittenRegions))
        continue;
      var instruction = map.Map(relative.InstructionOffset,
        $"relative instruction {relative.InstructionOffset:X4}");
      var target = map.Map(relative.TargetOffset, $"relative target {relative.TargetOffset:X4}");
      var rewritten = relative with { InstructionOffset = instruction, TargetOffset = target };
      // Whole-function moves preserve instruction widths. An otherwise valid short transfer
      // crossing a region boundary may not survive the new placement.
      if (keepSourceOnShortOverflow && relative.EncodedLength == 2
          && !FitsSByte((long)target - instruction - 2))
        return source;
      PatchRelative(result.Code, rewritten);
      result.RelativeFixups.Add(rewritten);
    }
    result.RelativeFixups.AddRange(generatedRelativeFixups);

    foreach (var fragment in source.Fragments) {
      if (rewrittenFragments.TryGetValue((fragment.Function, fragment.BlockId), out var rewritten))
        result.Fragments.Add(rewritten);
      else if (rebuiltFunctions?.Contains(fragment.Function) != false)
        throw new LinkException($"fragment {fragment.Function}#{fragment.BlockId} was lost during post-link rewriting");
      else
        result.Fragments.Add(fragment with {
          Offset = map.Map(fragment.Offset, $"fragment {fragment.Function}#{fragment.BlockId}"),
        });
    }

    return result;
  }

  private static FunctionRegion[] PlanFunctionRegions(string unit, FunctionRegion[] original, PostLinkProfile profile) {
    var placement = original.ToArray();
    for (var start = 0; start < original.Length;) {
      var end = start + 1;
      while (end < original.Length && original[end - 1].End == original[end].Start)
        ++end;
      var run = original[start..end];
      var identities = run.Select(region => new PostLinkFunctionId(unit, region.Name)).ToArray();
      var order = TemporalFunctionClustering.Plan(identities, profile);
      for (var index = 0; index < order.Length; ++index)
        placement[start + index] = run[order[index]];
      start = end;
    }
    return placement;
  }

  // O0370: compact startup-only procedures within contiguous runs of independently returning
  // functions. The first region stays anchored so entry/fall-through from preceding opaque code
  // does not change. Opaque bytes, non-returning regions and unit boundaries are barriers.
  private static FunctionRegion[] ClusterStartupFunctions(PbuFile source, FunctionRegion[] regions,
      PostLinkProfile profile) {
    var placement = regions.ToArray();
    for (var start = 0; start < regions.Length;) {
      if (!EndsInReturn(source, regions[start])) {
        ++start;
        continue;
      }

      var end = start + 1;
      while (end < regions.Length && regions[end - 1].End == regions[end].Start
          && EndsInReturn(source, regions[end]))
        ++end;

      var run = regions[start..end];
      if (run.Length > 2 && run.Any(region => HasPhase(region, profile.SteadyStateBlockCounts))
          && !HasCrossingShortTransfer(source, run)) {
        bool StartupOnly(FunctionRegion region) => HasPhase(region, profile.StartupBlockCounts)
          && !HasPhase(region, profile.SteadyStateBlockCounts);

        var movable = run.Skip(1);
        var ordered = movable.Where(StartupOnly).Concat(movable.Where(region => !StartupOnly(region))).ToArray();
        ordered.CopyTo(placement, start + 1);
      }
      start = end;
    }
    return placement;
  }

  private static bool HasPhase(FunctionRegion region, IReadOnlyDictionary<PostLinkBlockId, ulong> counts)
    => region.Fragments.Any(fragment => counts.GetValueOrDefault(new(region.Name, fragment.BlockId)) > 0);

  private static bool EndsInReturn(PbuFile source, FunctionRegion region) {
    var last = region.Fragments[^1];
    if (last.Control != PbuFragmentControlKind.Preserve || last.Successors.Count != 0
        || last.Length == 0 || region.End > source.Code.Length)
      return false;
    var end = checked((int)region.End);
    // The complete CFG has no successor and the recorded terminal block ends in RET/RETF.
    return source.Code[end - 1] is 0xC3 or 0xCB
      || last.Length >= 3 && source.Code[end - 3] is 0xC2 or 0xCA;
  }

  private static bool HasCrossingShortTransfer(PbuFile source, FunctionRegion[] run) {
    // Retained short branches cannot be widened by the existing rewriter. Moving a whole region
    // leaves its internal displacements unchanged but may invalidate an inter-region short edge.
    foreach (var fixup in source.RelativeFixups) {
      if (fixup.EncodedLength != 2)
        continue;
      var from = Array.FindIndex(run, region => fixup.InstructionOffset >= region.Start
        && fixup.InstructionOffset < region.End);
      var to = Array.FindIndex(run, region => fixup.TargetOffset >= region.Start && fixup.TargetOffset < region.End);
      if (from != to)
        return true;
    }
    return false;
  }

  private static (IReadOnlyList<FragmentBuild> Placement, IReadOnlyList<(uint Start, uint End)> RewrittenRegions)
      CreatePlacement(PbuFile source, IReadOnlyList<RegionPlacement> regions,
      IReadOnlySet<PostLinkBlockId> coldBlocks, IReadOnlyDictionary<string, int> entryPadding,
      IReadOnlyDictionary<PostLinkBlockId, TailMerge> tailMerges) {
    var placement = new List<FragmentBuild>();
    var cold = new List<FragmentBuild>();
    var rewritten = new List<(uint Start, uint End)>();
    var cursor = 0u;

    void AddOpaque(uint start, uint end) {
      if (start < end)
        placement.Add(FragmentBuild.Opaque(start, end - start));
    }

    foreach (var (slot, region, order) in regions) {
      // The slot determines where opaque gaps remain, not the region moved into that slot.
      AddOpaque(cursor, slot.Start);
      // O0377 inserts only before whole procedures, after clustering. Old entry
      // addresses map to the first real instruction, not the padding.
      if (entryPadding.TryGetValue(region.Name, out var pad) && pad > 0)
        placement.Add(FragmentBuild.Padding(checked((uint)pad)));
      if (order is null)
        AddOpaque(region.Start, region.End);
      else {
        foreach (var fragment in order) {
          var id = new PostLinkBlockId(fragment.Function, fragment.BlockId);
          var destination = coldBlocks.Contains(id) ? cold : placement;
          if (tailMerges.TryGetValue(id, out var survivor))
            destination.Add(new(fragment with {
              BodyLength = survivor.PrefixLength,
              Control = PbuFragmentControlKind.Unconditional,
              PrimaryTargetBlockId = survivor.SurvivorBlockId,
              SecondaryTargetBlockId = -1,
              Condition = 0,
              Successors = [survivor.SurvivorBlockId],
            }) { JumpTargetOffset = survivor.SurvivorOffset });
          else
            destination.Add(new(fragment));
        }
        rewritten.Add((region.Start, region.End));
      }
      cursor = slot.End;
    }

    // Only the final fragment-aware function is a proven control-flow boundary.
    // Keep trailing opaque code outside the cold region.
    placement.AddRange(cold);
    AddOpaque(cursor, checked((uint)source.Code.Length));
    return (placement, rewritten);
  }

  private static FunctionBuild BuildPlacement(PbuFile source, IReadOnlyList<FragmentBuild> builds) {
    var physicalIndex = RelaxPlacement(builds, source.CpuFlags.HasFlag(PbuCpuFlags.Needs386));

    var bytes = new List<byte>(source.Code.Length);
    var spans = new List<BodySpan>();
    var points = new List<BlockStartMap>();
    var fragments = new List<PbuFragment>();
    var relativeFixups = new List<PbuRelativeFixup>();

    foreach (var build in builds) {
      var fragment = build.Fragment;
      if (build.IsPadding) {
        bytes.AddRange(Enumerable.Repeat((byte)0x90, checked((int)fragment.BodyLength)));
        continue;
      }
      var bodyLength = checked((int)fragment.BodyLength);
      if (fragment.Offset + fragment.BodyLength > source.Code.Length)
        throw new LinkException($"fragment {fragment.Function}#{fragment.BlockId} body exceeds unit code");
      var body = source.Code.AsSpan(checked((int)fragment.Offset), bodyLength);
      bytes.AddRange(body.ToArray());
      spans.Add(new(fragment.Offset, fragment.BodyLength, build.Start));
      if (build.IsOpaque)
        continue;

      points.Add(new(fragment.Offset, build.Start));
      var controlStart = checked(build.Start + fragment.BodyLength);
      EmitControl(build.Control, fragment.Function, controlStart, builds, physicalIndex, bytes, relativeFixups);
      fragments.Add(fragment with {
        Offset = build.Start,
        Length = checked(fragment.BodyLength + (uint)build.Control.TotalLength),
      });
    }

    return new(bytes.ToArray(), spans, points, fragments, relativeFixups);
  }

  internal static (int Count, long Length, int[] Blocks) MeasureBranchIslands(
      IReadOnlyList<PbuFragment> fragments, IReadOnlyList<int> order) {
    var byId = fragments.ToDictionary(fragment => fragment.BlockId);
    var builds = order.Select(blockId => new FragmentBuild(byId[blockId])).ToArray();
    RelaxPlacement(builds, false);
    var islands = builds.Where(build => build.Control.ConditionalLength == 5).ToArray();
    return (islands.Length, builds.Sum(build => (long)build.Fragment.BodyLength + build.Control.TotalLength),
      islands.SelectMany(build => new[] { build.Control.ConditionalTarget, build.Fragment.BlockId })
        .Distinct().ToArray());
  }

  /// <summary>Chooses terminal control and relaxes every branch of an ordered placement starting at 0.</summary>
  private static Dictionary<PostLinkBlockId, int> RelaxPlacement(IReadOnlyList<FragmentBuild> builds, bool allow386) {
    var physicalIndex = builds
      .Select((build, index) => (Build: build, Index: index))
      .Where(item => !item.Build.IsOpaque)
      .ToDictionary(item => new PostLinkBlockId(item.Build.Fragment.Function, item.Build.Fragment.BlockId),
        item => item.Index);

    for (var index = 0; index < builds.Count; ++index) {
      var build = builds[index];
      // A jump into a survivor's interior can never become a fall-through to its start.
      var next = index + 1 < builds.Count && !builds[index + 1].IsOpaque && build.JumpTargetOffset == 0
        && builds[index + 1].Fragment.Function == build.Fragment.Function
        ? builds[index + 1].Fragment.BlockId : -1;
      build.Control = ControlState.Create(build.Fragment, next, allow386);
      build.Control.JumpTargetOffset = build.JumpTargetOffset;
    }

    for (;;) {
      ComputeStarts(builds, 0);
      var changed = false;
      for (var index = 0; index < builds.Count; ++index)
        changed |= TryRelax(builds, index, physicalIndex);
      if (!changed)
        break;
    }
    ComputeStarts(builds, 0);
    return physicalIndex;
  }

  private static void ComputeStarts(IReadOnlyList<FragmentBuild> builds, uint start) {
    var cursor = start;
    foreach (var build in builds) {
      build.Start = cursor;
      cursor = checked(cursor + build.Fragment.BodyLength + (uint)build.Control.TotalLength);
    }
  }

  private static bool TryRelax(IReadOnlyList<FragmentBuild> builds, int sourceIndex,
      IReadOnlyDictionary<PostLinkBlockId, int> physicalIndex) {
    var build = builds[sourceIndex];
    var state = build.Control;
    var changed = false;
    var oldTotal = state.TotalLength;

    if (state.ConditionalLength > 2) {
      var candidateTotal = oldTotal - state.ConditionalLength + 2;
      var target = AdjustedTarget(builds, physicalIndex, sourceIndex, state.ConditionalTarget,
        candidateTotal - oldTotal);
      var branchStart = checked((long)build.Start + build.Fragment.BodyLength);
      if (FitsSByte(target - (branchStart + 2))) {
        state.ConditionalLength = 2;
        changed = true;
      }
    }

    if (state.JumpLength > 2) {
      var beforeJump = state.ConditionalLength;
      var currentTotal = state.TotalLength;
      var candidateTotal = currentTotal - state.JumpLength + 2;
      var target = AdjustedTarget(builds, physicalIndex, sourceIndex, state.JumpTarget,
        candidateTotal - oldTotal) + state.JumpTargetOffset;
      var branchStart = checked((long)build.Start + build.Fragment.BodyLength + (uint)beforeJump);
      if (FitsSByte(target - (branchStart + 2))) {
        state.JumpLength = 2;
        changed = true;
      }
    }

    return changed;
  }

  private static long AdjustedTarget(IReadOnlyList<FragmentBuild> builds,
      IReadOnlyDictionary<PostLinkBlockId, int> physicalIndex, int sourceIndex, int targetBlockId, int sourceLengthDelta) {
    var targetId = new PostLinkBlockId(builds[sourceIndex].Fragment.Function, targetBlockId);
    if (targetBlockId < 0 || !physicalIndex.TryGetValue(targetId, out var targetIndex))
      throw new LinkException($"fragment control references missing target block {targetBlockId}");
    var target = (long)builds[targetIndex].Start;
    if (targetIndex > sourceIndex)
      target += sourceLengthDelta;
    return target;
  }

  private static void EmitControl(ControlState state, string function, uint start, IReadOnlyList<FragmentBuild> builds,
      IReadOnlyDictionary<PostLinkBlockId, int> physicalIndex, List<byte> output,
      List<PbuRelativeFixup> relativeFixups) {
    var cursor = start;
    if (state.ConditionalLength > 0) {
      var target = builds[physicalIndex[new(function, state.ConditionalTarget)]].Start;
      EmitConditional(output, cursor, state.ConditionalCondition, state.ConditionalLength, target);
      relativeFixups.Add(new(cursor, checked((byte)state.ConditionalLength),
        PbuRelativeFixupKind.Conditional, state.ConditionalCondition, target));
      cursor += (uint)state.ConditionalLength;
    }
    if (state.JumpLength > 0) {
      var target = checked(builds[physicalIndex[new(function, state.JumpTarget)]].Start + state.JumpTargetOffset);
      EmitJump(output, cursor, state.JumpLength, target);
      relativeFixups.Add(new(cursor, checked((byte)state.JumpLength), PbuRelativeFixupKind.Jump, 0, target));
    }
  }

  private static void EmitConditional(List<byte> output, uint start, byte condition, int length, uint target) {
    switch (length) {
      case 2: {
        var displacement = checked((long)target - (start + 2L));
        if (!FitsSByte(displacement))
          throw new LinkException($"short conditional branch at {start:X4} is out of range ({displacement})");
        output.Add((byte)(0x70 | condition));
        output.Add(unchecked((byte)(sbyte)displacement));
        break;
      }
      case 4:
        output.Add(0x0F);
        output.Add((byte)(0x80 | condition));
        AddWord(output, unchecked((ushort)(target - (start + 4))));
        break;
      case 5:
        output.Add((byte)(0x70 | (condition ^ 1)));
        output.Add(0x03);
        output.Add(0xE9);
        AddWord(output, unchecked((ushort)(target - (start + 5))));
        break;
      default:
        throw new LinkException($"unsupported conditional encoding length {length}");
    }
  }

  private static void EmitJump(List<byte> output, uint start, int length, uint target) {
    switch (length) {
      case 2: {
        var displacement = checked((long)target - (start + 2L));
        if (!FitsSByte(displacement))
          throw new LinkException($"short jump at {start:X4} is out of range ({displacement})");
        output.Add(0xEB);
        output.Add(unchecked((byte)(sbyte)displacement));
        break;
      }
      case 3:
        output.Add(0xE9);
        AddWord(output, unchecked((ushort)(target - (start + 3))));
        break;
      default:
        throw new LinkException($"unsupported jump encoding length {length}");
    }
  }

  private static void PatchRelative(byte[] code, PbuRelativeFixup fixup) {
    var start = checked((int)fixup.InstructionOffset);
    var target = fixup.TargetOffset;
    switch (fixup.Kind, fixup.EncodedLength) {
      case (PbuRelativeFixupKind.Call, 3):
        if (code[start] != 0xE8)
          throw new LinkException($"relative CALL record at {start:X4} does not point at E8");
        Patch16(code, start + 1, unchecked((ushort)(target - (fixup.InstructionOffset + 3))));
        break;
      case (PbuRelativeFixupKind.Jump, 2): {
        if (code[start] != 0xEB)
          throw new LinkException($"relative short-JMP record at {start:X4} does not point at EB");
        var displacement = checked((long)target - (fixup.InstructionOffset + 2L));
        if (!FitsSByte(displacement))
          throw new LinkException($"retained short jump at {start:X4} became out of range ({displacement})");
        code[start + 1] = unchecked((byte)(sbyte)displacement);
        break;
      }
      case (PbuRelativeFixupKind.Jump, 3):
        if (code[start] != 0xE9)
          throw new LinkException($"relative near-JMP record at {start:X4} does not point at E9");
        Patch16(code, start + 1, unchecked((ushort)(target - (fixup.InstructionOffset + 3))));
        break;
      case (PbuRelativeFixupKind.Conditional, 2): {
        if (code[start] is not (>= 0x70 and <= 0x7F))
          throw new LinkException($"relative short-Jcc record at {start:X4} does not point at Jcc");
        var displacement = checked((long)target - (fixup.InstructionOffset + 2L));
        if (!FitsSByte(displacement))
          throw new LinkException($"retained short conditional at {start:X4} became out of range ({displacement})");
        code[start + 1] = unchecked((byte)(sbyte)displacement);
        break;
      }
      case (PbuRelativeFixupKind.Conditional, 4):
        if (code[start] != 0x0F || code[start + 1] is not (>= 0x80 and <= 0x8F))
          throw new LinkException($"relative near-Jcc record at {start:X4} does not point at 0F 8x");
        Patch16(code, start + 2, unchecked((ushort)(target - (fixup.InstructionOffset + 4))));
        break;
      case (PbuRelativeFixupKind.Conditional, 5):
        if (code[start] is not (>= 0x70 and <= 0x7F) || code[start + 1] != 0x03 || code[start + 2] != 0xE9)
          throw new LinkException($"relative 8086 long-Jcc record at {start:X4} is malformed");
        Patch16(code, start + 3, unchecked((ushort)(target - (fixup.InstructionOffset + 5))));
        break;
      default:
        throw new LinkException($"unsupported retained relative fixup {fixup.Kind}/{fixup.EncodedLength} at {start:X4}");
    }
  }

  private static bool IsReplacedTerminal(uint instructionOffset, IReadOnlyList<PbuFragment> fragments,
      IReadOnlyList<(uint Start, uint End)> rewrittenRegions) {
    if (!rewrittenRegions.Any(region => instructionOffset >= region.Start && instructionOffset < region.End))
      return false;
    foreach (var fragment in fragments)
      if (instructionOffset >= fragment.Offset + fragment.BodyLength
          && instructionOffset < fragment.Offset + fragment.Length)
        return true;
    return false;
  }

  private static void ValidateOrder(FunctionRegion region, IReadOnlyList<int> order) {
    ArgumentNullException.ThrowIfNull(order);
    var ids = region.Fragments.Select(fragment => fragment.BlockId).ToHashSet();
    if (order.Count != ids.Count || order.Distinct().Count() != order.Count || order.Any(block => !ids.Contains(block)))
      throw new LinkException($"post-link order for {region.Name} must contain every block exactly once");
    if (order.Count != 0 && order[0] != 0)
      throw new LinkException($"post-link order for {region.Name} must keep entry block #0 first");
  }

  private static PbuFile CloneShell(PbuFile source, byte[] code) {
    var result = new PbuFile {
      Name = source.Name,
      CpuFlags = source.CpuFlags,
      Foreign = source.Foreign,
      LinkTimeIr = source.LinkTimeIr,
      Code = code,
      Data = source.Data.ToArray(),
      BssSize = source.BssSize,
    };
    result.Imports.AddRange(source.Imports);
    result.Commons.AddRange(source.Commons);
    result.FarSegments.AddRange(source.FarSegments);
    return result;
  }

  private static ushort CheckedWord(uint value, string what) {
    if (value > ushort.MaxValue)
      throw new LinkException($"{what} {value:X} does not fit the 16-bit code model");
    return (ushort)value;
  }

  private static ushort Read16(byte[] image, int site) {
    if ((uint)site + 1 >= image.Length)
      throw new LinkException($"16-bit fixup site {site:X4} lies outside its image");
    return (ushort)(image[site] | image[site + 1] << 8);
  }

  private static void Patch16(byte[] image, int site, ushort value) {
    if ((uint)site + 1 >= image.Length)
      throw new LinkException($"16-bit fixup site {site:X4} lies outside its image");
    image[site] = (byte)value;
    image[site + 1] = (byte)(value >> 8);
  }

  private static void AddWord(List<byte> output, ushort value) {
    output.Add((byte)value);
    output.Add((byte)(value >> 8));
  }

  private static bool FitsSByte(long value) => value is >= sbyte.MinValue and <= sbyte.MaxValue;

  private sealed class ControlState {
    public int ConditionalLength { get; set; }
    public int ConditionalTarget { get; private init; } = -1;
    public byte ConditionalCondition { get; private init; }
    public int JumpLength { get; set; }
    public int JumpTarget { get; private init; } = -1;
    public uint JumpTargetOffset { get; set; }
    public int TotalLength => this.ConditionalLength + this.JumpLength;

    public static ControlState Create(PbuFragment fragment, int nextBlockId, bool allow386) {
      var conditionalLong = allow386 ? 4 : 5;
      return fragment.Control switch {
        PbuFragmentControlKind.Preserve => new(),
        PbuFragmentControlKind.Unconditional when fragment.PrimaryTargetBlockId == nextBlockId => new(),
        PbuFragmentControlKind.Unconditional when fragment.PrimaryTargetBlockId >= 0 => new() {
          JumpLength = 3,
          JumpTarget = fragment.PrimaryTargetBlockId,
        },
        PbuFragmentControlKind.Conditional when fragment.PrimaryTargetBlockId < 0 || fragment.SecondaryTargetBlockId < 0
          => throw new LinkException($"conditional fragment {fragment.Function}#{fragment.BlockId} has incomplete targets"),
        PbuFragmentControlKind.Conditional when fragment.SecondaryTargetBlockId == nextBlockId => new() {
          ConditionalLength = conditionalLong,
          ConditionalTarget = fragment.PrimaryTargetBlockId,
          ConditionalCondition = fragment.Condition,
        },
        PbuFragmentControlKind.Conditional when fragment.PrimaryTargetBlockId == nextBlockId => new() {
          ConditionalLength = conditionalLong,
          ConditionalTarget = fragment.SecondaryTargetBlockId,
          ConditionalCondition = (byte)(fragment.Condition ^ 1),
        },
        PbuFragmentControlKind.Conditional => new() {
          ConditionalLength = conditionalLong,
          ConditionalTarget = fragment.PrimaryTargetBlockId,
          ConditionalCondition = fragment.Condition,
          JumpLength = 3,
          JumpTarget = fragment.SecondaryTargetBlockId,
        },
        _ => throw new LinkException($"invalid control metadata for fragment {fragment.Function}#{fragment.BlockId}"),
      };
    }
  }

  private sealed class FragmentBuild(PbuFragment fragment) {
    public PbuFragment Fragment { get; } = fragment;
    public bool IsOpaque { get; private init; }

    public bool IsPadding { get; private init; }

    public static FragmentBuild Opaque(uint offset, uint length)
      => new(new("", -1, offset, length, length, PbuFragmentControlKind.Preserve, -1, -1, 0, [])) {
        IsOpaque = true,
      };

    /// <summary>O0377 NOP fill: occupies output space but maps no source bytes.</summary>
    public static FragmentBuild Padding(uint length)
      => new(new("", -1, 0, length, length, PbuFragmentControlKind.Preserve, -1, -1, 0, [])) {
        IsOpaque = true,
        IsPadding = true,
      };

    public ControlState Control { get; set; } = null!;
    public uint Start { get; set; }

    /// <summary>O0399: byte offset inside the jump target's body where a shared suffix begins.</summary>
    public uint JumpTargetOffset { get; init; }
  }

  private sealed record FunctionBuild(
    byte[] Bytes,
    IReadOnlyList<BodySpan> BodySpans,
    IReadOnlyList<BlockStartMap> BlockStarts,
    IReadOnlyList<PbuFragment> Fragments,
    IReadOnlyList<PbuRelativeFixup> RelativeFixups);

  private readonly record struct BodySpan(uint OldStart, uint Length, uint NewStart);
  private readonly record struct BlockStartMap(uint OldOffset, uint NewOffset);

  private sealed record FunctionRegion(string Name, uint Start, uint End, IReadOnlyList<PbuFragment> Fragments) {
    public static FunctionRegion Create(string name, PbuFragment[] fragments) {
      if (fragments.Length == 0)
        throw new LinkException($"fragment function {name} is empty");
      var ordered = fragments.OrderBy(fragment => fragment.Offset).ToArray();
      var ids = new HashSet<int>();
      for (var index = 0; index < ordered.Length; ++index) {
        var fragment = ordered[index];
        if (!ids.Add(fragment.BlockId))
          throw new LinkException($"fragment function {name} repeats block #{fragment.BlockId}");
        if (fragment.BodyLength > fragment.Length)
          throw new LinkException($"fragment {name}#{fragment.BlockId} body exceeds its byte range");
        if (fragment.Control == PbuFragmentControlKind.Preserve && fragment.BodyLength != fragment.Length)
          throw new LinkException($"preserved fragment {name}#{fragment.BlockId} must retain its complete byte range");
        if (index > 0 && ordered[index - 1].Offset + ordered[index - 1].Length != fragment.Offset)
          throw new LinkException($"fragment function {name} does not form one contiguous code region");
      }
      return new(name, ordered[0].Offset,
        checked(ordered[^1].Offset + ordered[^1].Length), ordered);
    }
  }

  private sealed class OffsetMap(uint oldEnd) {
    private readonly List<(uint OldStart, uint Length, uint NewStart)> _spans = [];
    private readonly Dictionary<uint, uint> _points = [];
    private uint _newEnd;

    public void AddSpan(uint oldStart, uint length, uint newStart) {
      if (length != 0)
        this._spans.Add((oldStart, length, newStart));
    }

    public void AddPoint(uint oldOffset, uint newOffset) => this._points[oldOffset] = newOffset;
    public void SetNewEnd(uint value) => this._newEnd = value;

    public uint Map(uint oldOffset, string what) {
      if (oldOffset == oldEnd)
        return this._newEnd;
      if (this._points.TryGetValue(oldOffset, out var point))
        return point;
      foreach (var span in this._spans)
        if (oldOffset >= span.OldStart && oldOffset < span.OldStart + span.Length)
          return checked(span.NewStart + oldOffset - span.OldStart);
      throw new LinkException($"{what} points into layout-dependent terminal bytes at {oldOffset:X4}");
    }
  }
}
