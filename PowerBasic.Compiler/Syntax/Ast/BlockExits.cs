namespace PowerBasic.Compiler.Syntax.Ast;

/// <summary>
/// The statements of a protected block (a <c>TRY</c> body, a <c>CATCH</c>) that jump out
/// of it. What the block promised to do on every exit - give the error trap back, run its
/// <c>FINALLY</c> - has to happen in front of the jump (#1024).
///
/// <para>
/// A <c>GOTO</c> leaves when its label stands outside the block. <c>RETURN</c> goes back to whichever
/// <c>GOSUB</c> came last, which the text does not say; it is known to be outside when the block holds
/// no label a <c>GOSUB</c> could have entered, and is left alone otherwise. <c>END</c>, <c>STOP</c> and
/// a bare <c>EXIT FAR</c> abandon the program or the frame and run no cleanup.
/// </para>
/// </summary>
internal sealed class BlockExits {
  private readonly HashSet<Statement> _statements = new(ReferenceEqualityComparer.Instance);
  private readonly IReadOnlySet<string> _labels;

  /// <summary>The statements that leave the block, or - an <c>ON n GOTO</c> - can leave it.</summary>
  public IReadOnlySet<Statement> Statements => this._statements;

  public bool LeavesTo(string label) => !this._labels.Contains(label);

  public BlockExits(IReadOnlyList<Statement> block) {
    this._labels = AstWalker.BlockPreOrder(block).OfType<LabelStmt>().Select(l => l.Name)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);
    // each block still to read, with the kinds of the constructs between it and the protected block
    var open = new Stack<(IReadOnlyList<Statement> Block, ExitKind[] Around)>([(block, [])]);
    while (open.TryPop(out var next))
      foreach (var statement in next.Block) {
        if (this.Leaves(statement, next.Around))
          this._statements.Add(statement);
        var around = KindOf(statement) is { } kind ? [.. next.Around, kind] : next.Around;
        foreach (var child in AstWalker.ChildBlocks(statement))
          open.Push((child, around));
      }
  }

  private bool Leaves(Statement statement, ExitKind[] around) => statement switch {
    ExitStmt { Kind: ExitKind.Sub or ExitKind.Function or ExitKind.Def } => true,
    ExitStmt exit => !around.Any(k => Matches(k, exit.Kind)),
    IterateStmt iterate => !around.Any(k => Matches(k, iterate.Kind)),
    GotoStmt jump => this.LeavesTo(jump.Target),
    OnGotoStmt { IsGosub: false } jump => jump.Targets.Any(this.LeavesTo),
    ReturnStmt { Target: { } target } => this.LeavesTo(target),
    ReturnStmt => this._labels.Count == 0,
    _ => false,
  };

  private static bool Matches(ExitKind construct, ExitKind named)
    => construct == named || named is ExitKind.Loop && construct is not (ExitKind.Select or ExitKind.If);

  private static ExitKind? KindOf(Statement statement) => statement switch {
    ForStmt or ForEachStmt => ExitKind.For,
    DoLoopStmt => ExitKind.Do,
    SelectStmt => ExitKind.Select,
    IfStmt { IsBlock: true } => ExitKind.If,
    _ => null,
  };
}
