namespace PowerBasic.Compiler.Hir;

/// <summary>Walks structured HIR statements without recursion, so bodies nested any depth cost no stack.</summary>
public static class HirWalker {

  /// <summary>
  /// Every statement in <paramref name="statements"/> and in the bodies nested inside them, in source
  /// order: a statement, then everything inside it, then its next sibling.
  /// </summary>
  public static IEnumerable<HirStatement> PreOrder(IEnumerable<HirStatement>? statements) {
    if (statements is null)
      yield break;
    var pending = new Stack<IEnumerator<HirStatement>>();
    pending.Push(statements.GetEnumerator());
    try {
      while (pending.Count > 0) {
        var current = pending.Peek();
        if (!current.MoveNext()) {
          pending.Pop().Dispose();
          continue;
        }
        if (current.Current is not { } statement)
          continue;
        yield return statement;
        if (NestedBodies(statement) is { } nested)
          pending.Push(nested.GetEnumerator());
      }
    } finally {
      while (pending.Count > 0)
        pending.Pop().Dispose();
    }
  }

  /// <summary>The statements of every body directly inside <paramref name="statement"/>, in order; null for a simple statement.</summary>
  private static IEnumerable<HirStatement>? NestedBodies(HirStatement statement) => statement switch {
    HirIfStatement conditional => (conditional.ThenBody ?? [])
      .Concat((conditional.ElseIfs ?? []).SelectMany(clause => clause.Body ?? []))
      .Concat(conditional.ElseBody ?? []),
    HirForStatement forLoop => forLoop.Body,
    HirDoLoopStatement doLoop => doLoop.Body,
    HirSelectStatement selection => (selection.Arms ?? []).SelectMany(arm => arm.Body ?? []),
    _ => null,
  };
}
