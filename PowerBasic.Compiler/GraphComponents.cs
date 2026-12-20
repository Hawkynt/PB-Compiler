namespace PowerBasic.Compiler;

/// <summary>
/// The strongly connected components of a directed graph, in one linear pass.
///
/// <para>
/// Passes that asked "does this successor lead back to the node?" walked the graph once per node,
/// which is quadratic on a long chain of IFs. Across an edge <c>b -&gt; s</c> the answer is exactly
/// "<c>s</c> is <c>b</c>, or both lie in one component", so one Tarjan pass answers every such query.
/// Iterative, because a 3000-block chain is deeper than the stack is willing to recurse.
/// </para>
/// </summary>
internal sealed class GraphComponents<T> where T : notnull {

  private readonly Dictionary<T, int> _component;
  private readonly HashSet<int> _cyclic = [];

  /// <summary>Components of every node reachable from <paramref name="roots"/>.</summary>
  public GraphComponents(IEnumerable<T> roots, Func<T, IEnumerable<T>> successors, IEqualityComparer<T> comparer) {
    this._component = new(comparer);
    var index = new Dictionary<T, int>(comparer);
    var low = new Dictionary<T, int>(comparer);
    var onStack = new HashSet<T>(comparer);
    var stack = new Stack<T>();
    var work = new Stack<(T Node, IEnumerator<T> Successors)>();
    var next = 0;
    var components = 0;

    foreach (var root in roots) {
      if (index.ContainsKey(root))
        continue;
      Enter(root);
      while (work.TryPeek(out var frame)) {
        if (frame.Successors.MoveNext()) {
          var successor = frame.Successors.Current;
          if (!index.ContainsKey(successor))
            Enter(successor);
          else if (onStack.Contains(successor))
            low[frame.Node] = Math.Min(low[frame.Node], index[successor]);
          continue;
        }

        work.Pop();
        if (work.TryPeek(out var parent))
          low[parent.Node] = Math.Min(low[parent.Node], low[frame.Node]);
        if (low[frame.Node] != index[frame.Node])
          continue;

        var id = components++;
        var size = 0;
        var selfLoop = false;
        T member;
        do {
          member = stack.Pop();
          onStack.Remove(member);
          this._component[member] = id;
          ++size;
          var current = member;
          selfLoop |= successors(member).Any(s => comparer.Equals(s, current));
        } while (!comparer.Equals(member, frame.Node));
        if (size > 1 || selfLoop)
          this._cyclic.Add(id);
      }
    }

    void Enter(T node) {
      index[node] = low[node] = next++;
      stack.Push(node);
      onStack.Add(node);
      work.Push((node, successors(node).ToList().GetEnumerator()));
    }
  }

  /// <summary>Whether the graph at construction time had the node; false for a node made since.</summary>
  public bool Knows(T node) => this._component.ContainsKey(node);

  /// <summary>Whether each node reaches the other (a node always shares a component with itself).</summary>
  public bool SameComponent(T a, T b) => this._component[a] == this._component[b];

  /// <summary>Whether a path of at least one edge leads from the node back to itself.</summary>
  public bool OnCycle(T node) => this._cyclic.Contains(this._component[node]);
}
