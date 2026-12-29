using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace PowerBasic.Compiler.Syntax.Ast;

/// <summary>
/// Walks every <see cref="Statement"/> and <see cref="Expression"/> inside a body. It does so by
/// reflection, so it is complete by construction - a newly added AST node is covered automatically,
/// and an analysis built on it cannot silently miss a reference. It deliberately does NOT descend into
/// separately compiled bodies: a lambda's body and nested SUB/FUNCTION/DEF FN definitions are
/// procedures of their own.
/// </summary>
public static class AstWalker {

  /// <summary>Every <see cref="Statement"/> and <see cref="Expression"/> textually inside <paramref name="root"/>, excluding separately compiled bodies.</summary>
  public static IEnumerable<object> DescendantNodes(object root) {
    var stack = new Stack<object?>();
    PushFlattened(stack, root);
    while (stack.Count > 0) {
      var node = stack.Pop();
      switch (node) {
        case Expression e:
          yield return e;
          if (e is LambdaExpr)
            break;                                  // the lambda body is a separate procedure
          foreach (var prop in PropertiesOf(e.GetType()))
            PushFlattened(stack, prop.GetValue(e));
          break;

        case SubDecl or FunctionDecl or DefFnDecl:
          break;                                    // nested definitions are separate procedures

        case Statement s:
          yield return s;
          foreach (var prop in PropertiesOf(s.GetType()))
            PushFlattened(stack, prop.GetValue(s));
          break;

        default:                                    // AST wrapper records (CaseArm, Parameter, ...) - recurse, do not yield
          if (node is not null && node.GetType().Namespace == AstNamespace)
            foreach (var prop in PropertiesOf(node.GetType()))
              PushFlattened(stack, prop.GetValue(node));
          break;
      }
    }
  }

  /// <summary>
  /// How many expressions deep <paramref name="root"/> nests: 1 for a leaf, one more for every operator,
  /// call or member access above it. Iterative, so it measures a tree the recursive passes could not. A
  /// lambda's body counts as nested in the lambda: its own expressions sit that much deeper.
  /// </summary>
  public static int ExpressionDepth(Expression root) {
    var deepest = 0;
    var stack = new Stack<(object? Node, int Depth)>();
    stack.Push((root, 0));
    var children = new Stack<object?>();
    while (stack.Count > 0) {
      var (node, depth) = stack.Pop();
      if (node is Expression) {
        deepest = Math.Max(deepest, ++depth);
      } else if (node is null || node.GetType().Namespace != AstNamespace) {
        continue;
      }
      foreach (var prop in PropertiesOf(node.GetType()))
        PushFlattened(children, prop.GetValue(node));
      while (children.Count > 0)
        stack.Push((children.Pop(), depth));
    }
    return deepest;
  }

  /// <summary>
  /// The statements of <paramref name="statements"/> and of the IF, FOR, DO and SELECT CASE bodies
  /// nested inside them, in source order: a statement, then everything inside it, then its next
  /// sibling. Iterative, so bodies nested any depth cost no stack.
  /// </summary>
  public static IEnumerable<Statement> BlockPreOrder(IEnumerable<Statement> statements) {
    var pending = new Stack<IEnumerator<Statement>>();
    pending.Push(statements.GetEnumerator());
    try {
      while (pending.Count > 0) {
        var current = pending.Peek();
        if (!current.MoveNext()) {
          pending.Pop().Dispose();
          continue;
        }
        var statement = current.Current;
        yield return statement;
        pending.Push(ChildBlocks(statement).SelectMany(block => block).GetEnumerator());
      }
    } finally {
      while (pending.Count > 0)
        pending.Pop().Dispose();
    }
  }

  /// <summary>The blocks a statement holds directly, in source order.</summary>
  public static IEnumerable<IReadOnlyList<Statement>> ChildBlocks(Statement statement) => statement switch {
    IfStmt conditional => [conditional.Then, .. conditional.ElseIfs.Select(clause => clause.Body), conditional.Else ?? []],
    ForStmt loop => [loop.Body],
    ForEachStmt loop => [loop.Body],
    DoLoopStmt loop => [loop.Body],
    SelectStmt selection => selection.Arms.Select(arm => arm.Body),
    TryStmt attempt => [attempt.Body, attempt.Catch ?? [], attempt.Finally ?? []],
    ArenaStmt arena => [arena.Body],
    GroupStmt group => [group.Body],
    _ => [],
  };

  private const string AstNamespace = "PowerBasic.Compiler.Syntax.Ast";

  // flatten a property value into the candidate AST objects it holds: nodes directly, list
  // elements, and ValueTuple fields (recursively); scalars/strings/nulls carry no AST nodes.
  private static void PushFlattened(Stack<object?> stack, object? value) {
    switch (value) {
      case null or string:
        return;
      case ITuple tuple:
        for (var i = 0; i < tuple.Length; i++)
          PushFlattened(stack, tuple[i]);
        return;
      case IEnumerable items:
        foreach (var item in items)
          PushFlattened(stack, item);
        return;
      default:
        stack.Push(value);
        return;
    }
  }

  private static readonly Dictionary<Type, PropertyInfo[]> _propertyCache = [];

  private static PropertyInfo[] PropertiesOf(Type type) {
    if (!_propertyCache.TryGetValue(type, out var properties))
      _propertyCache[type] = properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
    return properties;
  }
}
