namespace PowerBasic.Compiler.Emit;

/// <summary>Reconciles incoming heat discrepancies without changing any observed outgoing total.</summary>
internal static class PostLinkFlowInference {

  internal static void Refine(IReadOnlyList<LinkedFragment> blocks, PostLinkProfile profile,
      Dictionary<(int Source, int Target), ulong> edges) {
    var byId = blocks.Select((block, index) => (block.BlockId, index))
      .ToDictionary(item => item.BlockId, item => item.index);
    var incoming = new UInt128[blocks.Count];
    foreach (var (edge, count) in edges)
      incoming[byId[edge.Target]] += count;

    var supply = new UInt128[blocks.Count];
    var demand = new UInt128[blocks.Count];
    for (var index = 0; index < blocks.Count; ++index) {
      var block = blocks[index];
      var heat = profile.BlockCounts.GetValueOrDefault(new(block.Function, block.BlockId));
      if (heat == 0)
        continue; // unobserved, not known cold
      if (incoming[index] > heat)
        supply[index] = incoming[index] - heat;
      else if (block.BlockId != 0)
        demand[index] = heat - incoming[index]; // entry can also receive calls from outside the CFG
    }
    if (!supply.Any(value => value != 0) || !demand.Any(value => value != 0))
      return;

    // Target nodes measure incoming flow; a separate node per branch enforces its fixed outgoing
    // total. A path from surplus to deficit can alternate between several branches and targets.
    var source = 2 * blocks.Count;
    var sink = source + 1;
    var network = new Network(sink + 1);
    for (var index = 0; index < blocks.Count; ++index) {
      if (supply[index] != 0)
        network.Add(source, index, supply[index]);
      if (demand[index] != 0)
        network.Add(index, sink, demand[index]);
    }
    var changes = new List<((int Source, int Target) Edge, Network.Arc Decrease, Network.Arc Increase)>();
    for (var index = 0; index < blocks.Count; ++index) {
      var block = blocks[index];
      var successors = block.Successors.Distinct().ToArray();
      var count = profile.BlockCounts.GetValueOrDefault(new(block.Function, block.BlockId));
      if (count == 0 || successors.Length < 2)
        continue;
      var branch = blocks.Count + index;
      foreach (var successor in successors) {
        var edge = (block.BlockId, successor);
        var current = edges.GetValueOrDefault(edge);
        var target = byId[successor];
        changes.Add((edge, network.Add(target, branch, current), network.Add(branch, target, count - current)));
      }
    }

    network.Maximize(source, sink);
    foreach (var (edge, decrease, increase) in changes)
      edges[edge] = checked((ulong)(edges.GetValueOrDefault(edge) - decrease.Flow + increase.Flow));
  }

  /// <summary>A deterministic residual network; capacities are widened for sums of ulong counts.</summary>
  private sealed class Network(int size) {
    private readonly List<Arc>[] _arcs = Enumerable.Range(0, size).Select(_ => new List<Arc>()).ToArray();

    public sealed class Arc(int target, int reverse, UInt128 capacity) {
      public int Target { get; } = target;
      public int Reverse { get; } = reverse;
      public UInt128 Remaining { get; set; } = capacity;
      public UInt128 Flow => capacity - this.Remaining;
    }

    public Arc Add(int from, int to, UInt128 capacity) {
      var forward = new Arc(to, this._arcs[to].Count, capacity);
      this._arcs[to].Add(new(from, this._arcs[from].Count, 0));
      this._arcs[from].Add(forward);
      return forward;
    }

    public void Maximize(int source, int sink) {
      var predecessor = new int[this._arcs.Length];
      var previousArc = new int[this._arcs.Length];
      while (this._FindPath(source, sink, predecessor, previousArc)) {
        var amount = UInt128.MaxValue;
        for (var node = sink; node != source; node = predecessor[node]) {
          var arc = this._arcs[predecessor[node]][previousArc[node]];
          if (arc.Remaining < amount)
            amount = arc.Remaining;
        }
        for (var node = sink; node != source; node = predecessor[node]) {
          var arc = this._arcs[predecessor[node]][previousArc[node]];
          arc.Remaining -= amount;
          this._arcs[node][arc.Reverse].Remaining += amount;
        }
      }
    }

    private bool _FindPath(int source, int sink, int[] predecessor, int[] previousArc) {
      Array.Fill(predecessor, -1);
      predecessor[source] = source;
      var queue = new Queue<int>();
      queue.Enqueue(source);
      while (queue.TryDequeue(out var from)) {
        var arcs = this._arcs[from];
        for (var index = 0; index < arcs.Count; ++index) {
          var arc = arcs[index];
          if (arc.Remaining == 0 || predecessor[arc.Target] != -1)
            continue;
          predecessor[arc.Target] = from;
          previousArc[arc.Target] = index;
          if (arc.Target == sink)
            return true;
          queue.Enqueue(arc.Target);
        }
      }
      return false;
    }
  }
}
