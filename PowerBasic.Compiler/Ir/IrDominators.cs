namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Dominator tree and dominance frontiers over an <see cref="IrFunction"/>'s CFG,
/// computed with the Cooper-Harvey-Kennedy iterative algorithm and Cytron's frontier
/// walk. Reused by the verifier (operands must dominate their uses) and by mem2reg
/// (phi placement at iterated dominance frontiers).
/// </summary>
public sealed class IrDominators {

  private readonly Dictionary<IrBasicBlock, IrBasicBlock> _idom = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrBasicBlock, int> _rpoIndex = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrBasicBlock, HashSet<IrBasicBlock>> _frontier = new(ReferenceEqualityComparer.Instance);
  private Dictionary<IrBasicBlock, (int Enter, int Exit)>? _treeOrder;
  private List<(IrBasicBlock Join, List<IrBasicBlock> Predecessors)>? _joins;

  /// <summary>The reachable blocks in reverse postorder (entry first).</summary>
  public IReadOnlyList<IrBasicBlock> ReversePostorder { get; }

  private IrDominators(IrFunction fn) {
    this.ReversePostorder = ComputeReversePostorder(fn.Entry!);
    for (var i = 0; i < this.ReversePostorder.Count; ++i)
      this._rpoIndex[this.ReversePostorder[i]] = i;
    this.ComputeIdoms();
    this.CaptureJoins();
  }

  /// <summary>Builds dominators for a function with a body; returns null for a declaration.</summary>
  public static IrDominators? Build(IrFunction fn) => fn.Entry is null ? null : new IrDominators(fn);

  /// <summary>The immediate dominator of a block (the entry's idom is itself).</summary>
  public IrBasicBlock? ImmediateDominatorOf(IrBasicBlock block) =>
    this._idom.GetValueOrDefault(block);

  /// <summary>The dominance frontier of a block (where its dominance stops).</summary>
  public IReadOnlyCollection<IrBasicBlock> FrontierOf(IrBasicBlock block) {
    if (this._joins is not null)
      this.ComputeFrontiers();
    return this._frontier.TryGetValue(block, out var f) ? f : [];
  }

  /// <summary>True if <paramref name="a"/> dominates <paramref name="b"/> (every path to b passes through a).</summary>
  public bool Dominates(IrBasicBlock a, IrBasicBlock b) {
    if (!this._rpoIndex.ContainsKey(b))
      return false;                                  // b unreachable: vacuously not dominated for our checks
    // a is on b's idom chain exactly when b's dominator-tree interval nests inside a's: one lookup
    // instead of a walk up a chain that is as long as the function in straight-line code
    var order = this._treeOrder ??= this.ComputeTreeOrder();
    return order.TryGetValue(a, out var outer) && order.TryGetValue(b, out var inner)
      && outer.Enter <= inner.Enter && inner.Exit <= outer.Exit;
  }

  /// <summary>Entry and exit times of a depth-first walk of the dominator tree, children in reverse postorder.</summary>
  private Dictionary<IrBasicBlock, (int Enter, int Exit)> ComputeTreeOrder() {
    var children = new Dictionary<IrBasicBlock, List<IrBasicBlock>>(ReferenceEqualityComparer.Instance);
    foreach (var block in this.ReversePostorder) {
      var idom = this._idom[block];
      if (ReferenceEquals(idom, block))
        continue;
      if (!children.TryGetValue(idom, out var list))
        children[idom] = list = [];
      list.Add(block);
    }
    var order = new Dictionary<IrBasicBlock, (int Enter, int Exit)>(ReferenceEqualityComparer.Instance);
    var clock = 0;
    var stack = new Stack<(IrBasicBlock Block, int Child)>();
    var root = this.ReversePostorder[0];
    order[root] = (clock++, 0);
    stack.Push((root, 0));
    while (stack.Count > 0) {
      var (block, child) = stack.Pop();
      if (children.TryGetValue(block, out var list) && child < list.Count) {
        stack.Push((block, child + 1));
        var next = list[child];
        order[next] = (clock++, 0);
        stack.Push((next, 0));
      } else
        order[block] = (order[block].Enter, clock++);
    }
    return order;
  }

  /// <summary>
  /// True if the unique CFG edge <paramref name="from"/> → <paramref name="to"/> dominates
  /// <paramref name="block"/>. Parallel edges and self-edges do not establish a branch fact.
  /// </summary>
  public bool EdgeDominates(IrBasicBlock from, IrBasicBlock to, IrBasicBlock block) {
    if (!this.IsReachable(from)
        || ReferenceEquals(from, to)
        || from.Successors.Count(successor => ReferenceEquals(successor, to)) != 1
        || !this.Dominates(to, block))
      return false;

    foreach (var predecessor in to.Predecessors.Where(this.IsReachable))
      if (!ReferenceEquals(predecessor, from) && !this.Dominates(to, predecessor))
        return false;
    return true;
  }

  /// <summary>Whether an edge advances in reverse postorder, without crossing a cycle boundary.</summary>
  internal bool IsForwardEdge(IrBasicBlock from, IrBasicBlock to)
    => this._rpoIndex.TryGetValue(from, out var first)
      && this._rpoIndex.TryGetValue(to, out var second) && first < second;

  /// <summary>The block's position in <see cref="ReversePostorder"/>; throws for an unreachable block.</summary>
  internal int ReversePostorderIndex(IrBasicBlock block) => this._rpoIndex[block];

  /// <summary>True if the given block is reachable from entry.</summary>
  public bool IsReachable(IrBasicBlock block) => this._rpoIndex.ContainsKey(block);

  private static List<IrBasicBlock> ComputeReversePostorder(IrBasicBlock entry) {
    var postorder = new List<IrBasicBlock>();
    var visited = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var stack = new Stack<(IrBasicBlock Block, IEnumerator<IrBasicBlock> Succ)>();

    visited.Add(entry);
    stack.Push((entry, entry.Successors.GetEnumerator()));
    while (stack.Count > 0) {
      var (block, succ) = stack.Peek();
      if (succ.MoveNext()) {
        var next = succ.Current;
        if (visited.Add(next))
          stack.Push((next, next.Successors.GetEnumerator()));
      } else {
        postorder.Add(block);
        stack.Pop();
      }
    }

    postorder.Reverse();
    return postorder;
  }

  private void ComputeIdoms() {
    var entry = this.ReversePostorder[0];
    this._idom[entry] = entry;

    bool changed;
    do {
      changed = false;
      for (var i = 1; i < this.ReversePostorder.Count; ++i) {
        var block = this.ReversePostorder[i];
        IrBasicBlock? newIdom = null;
        foreach (var pred in block.Predecessors) {
          if (!this._idom.ContainsKey(pred))
            continue;                                // not yet processed
          newIdom = newIdom is null ? pred : this.Intersect(pred, newIdom);
        }
        if (newIdom is not null && (!this._idom.TryGetValue(block, out var cur) || !ReferenceEquals(cur, newIdom))) {
          this._idom[block] = newIdom;
          changed = true;
        }
      }
    } while (changed);
  }

  private IrBasicBlock Intersect(IrBasicBlock a, IrBasicBlock b) {
    while (!ReferenceEquals(a, b)) {
      while (this._rpoIndex[a] > this._rpoIndex[b])
        a = this._idom[a];
      while (this._rpoIndex[b] > this._rpoIndex[a])
        b = this._idom[b];
    }
    return a;
  }

  /// <summary>
  /// Records the joins - reachable blocks with two or more reachable predecessors - as the CFG stands
  /// now, so the frontiers, which most users never ask for, can be computed on first demand and still
  /// describe this CFG even if the function has been edited since.
  /// </summary>
  private void CaptureJoins() {
    this._joins = [];
    foreach (var block in this.ReversePostorder) {
      var preds = block.Predecessors.Where(this.IsReachable).ToList();
      if (preds.Count >= 2)
        this._joins.Add((block, preds));
    }
  }

  private void ComputeFrontiers() {
    foreach (var block in this.ReversePostorder)
      this._frontier[block] = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);

    foreach (var (block, preds) in this._joins!) {
      var idom = this._idom[block];
      foreach (var pred in preds) {
        var runner = pred;
        while (!ReferenceEquals(runner, idom)) {
          this._frontier[runner].Add(block);
          runner = this._idom[runner];
        }
      }
    }
    this._joins = null;
  }
}
