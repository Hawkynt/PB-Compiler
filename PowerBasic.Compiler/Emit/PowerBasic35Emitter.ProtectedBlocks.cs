using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Emit;

/// <summary>
/// A jump out of a lifted <c>TRY</c> (#1024). It may not go straight to its goal: the handler has to be
/// put back and the <c>FINALLY</c> has to run. So it notes its number, goes to the end of the block like
/// everything else, and is carried out there, behind the cleanup.
/// </summary>
public sealed partial class PowerBasic35Emitter {

  /// <summary>The jumps out of one TRY, in the order of their numbers.</summary>
  private sealed class LiftedLeave(int id) {
    public string Variable { get; } = $"Stryleave{id}%";
    public List<Statement> Jumps { get; } = [];
  }

  /// <summary>A block being written: what leaves it, and the label in front of its cleanup.</summary>
  private sealed record LiftedRegion(BlockExits Exits, string CleanupLabel, LiftedLeave Leave);

  private readonly Stack<LiftedRegion> _liftedRegions = new();

  private void BlockIn(LiftedRegion region, IReadOnlyList<Statement> body) {
    this._liftedRegions.Push(region);
    this.Block(body);
    this._liftedRegions.Pop();
  }

  /// <summary>Writes <paramref name="statement"/> as a jump to the cleanup when it leaves the innermost region.</summary>
  private bool WriteLeave(Statement statement) {
    if (!this._liftedRegions.TryPeek(out var region))
      return false;
    if (statement is OnGotoStmt { IsGosub: false } many) {
      if (!region.Exits.Statements.Contains(many))
        return false;
      // the labels outside are tested one by one, the rest stays an ON GOTO
      var selector = $"Stryon{++this._tempCounter}%";
      this.Line($"{selector} = {this.Expr(many.Selector)}");
      for (var i = 0; i < many.Targets.Count; ++i)
        if (region.Exits.LeavesTo(many.Targets[i])) {
          this.Line($"IF {selector} = {i + 1} THEN");
          ++this._indent;
          this.WriteJumpToCleanup(region, new GotoStmt(many.Position, many.Targets[i]));
          --this._indent;
          this.Line("END IF");
        }
      this.Line($"ON {selector} GOTO {string.Join(", ", many.Targets.Select(Id))}");
      return true;
    }
    if (!region.Exits.Statements.Contains(statement))
      return false;
    this.WriteJumpToCleanup(region, statement);
    return true;
  }

  private void WriteJumpToCleanup(LiftedRegion region, Statement jump) {
    region.Leave.Jumps.Add(jump);
    this.Line($"{region.Leave.Variable} = {region.Leave.Jumps.Count}");
    this.Line($"GOTO {region.CleanupLabel}");
  }

  /// <summary>
  /// Behind the cleanup: carries out the jump that came through it. The block around may be a TRY it
  /// leaves as well. A jump of one line stays on the IF's line, where an EXIT IF still means the IF
  /// the program wrote.
  /// </summary>
  private void WriteLeaving(LiftedLeave leave) {
    for (var i = 0; i < leave.Jumps.Count; ++i) {
      var jump = leave.Jumps[i];
      var start = this._sb.Length;
      this.WriteOuterJump(jump);
      var text = this._sb.ToString(start, this._sb.Length - start);
      this._sb.Length = start;
      var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
      if (lines.Length == 1) {
        this.Line($"IF {leave.Variable} = {i + 1} THEN {lines[0]}");
        continue;
      }
      this.Line($"IF {leave.Variable} = {i + 1} THEN");
      ++this._indent;
      foreach (var line in lines)
        this.Line(line);
      --this._indent;
      this.Line("END IF");
    }
  }

  /// <summary>A jump as it stands in the current block. One made here (from an ON GOTO, for an Outcome) is judged by what it does, not by identity.</summary>
  private void WriteOuterJump(Statement jump) {
    if (this._liftedRegions.TryPeek(out var outer)
        && (jump is GotoStmt go ? outer.Exits.LeavesTo(go.Target) : jump is ExitStmt { Kind: ExitKind.Sub or ExitKind.Function }))
      this.WriteJumpToCleanup(outer, jump);
    else
      this.WriteStatementCore(jump);
  }
}
