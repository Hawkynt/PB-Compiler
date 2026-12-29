using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Leaving a <c>TRY</c> or a <c>CATCH</c> by a jump (#1024). The block gives the error
/// trap back and runs its <c>FINALLY</c> on every way out, and there is one copy of that code: a jump
/// notes where it goes on, takes the same edge as falling off the end, and the end of the cleanup
/// sends it on its way. Blocks inside one another are left from the inside out.
/// </summary>
public sealed partial class IrLowering {

  /// <summary>One block being lowered whose exits have something to do first.</summary>
  private sealed class ProtectedRegion(BlockExits exits, Action enterCleanup, LeaveSwitch leave) {
    public BlockExits Exits => exits;

    /// <summary>Ends the current block with the edge into the cleanup.</summary>
    public Action EnterCleanup => enterCleanup;

    public LeaveSwitch Leave => leave;
  }

  /// <summary>Where the jumps out of one TRY go on after its cleanup: a slot holding 0 for none, else the number of one.</summary>
  private sealed class LeaveSwitch {
    public IrAlloca? Slot { get; set; }
    public List<IrBasicBlock> GoesOn { get; } = [];
  }

  private readonly Stack<ProtectedRegion> _regions = new();

  private void LowerRegion(IReadOnlyList<Statement> body, ProtectedRegion region) {
    this._regions.Push(region);
    try {
      this.LowerStatements(body);
    } finally {
      this._regions.Pop();
    }
  }

  /// <summary>
  /// Runs the cleanup of every open region a jump leaves, from the inside out, and stands behind the
  /// outermost one afterwards.
  /// </summary>
  private void LeaveRegions(Func<BlockExits, bool> leaves) {
    if (!this._regions.TryPeek(out var region) || !leaves(region.Exits))
      return;
    this._regions.Pop();
    try {
      var leave = region.Leave;
      leave.Slot ??= this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(IrType.I16) { Name = "try.leave" });
      var goesOn = this.NewBlock("try.leaves");
      leave.GoesOn.Add(goesOn);
      this._b.Store(new IrConstantInt(IrType.I16, leave.GoesOn.Count), leave.Slot);
      region.EnterCleanup();
      this._b.Position(goesOn);
      this.LeaveRegions(leaves);
    } finally {
      this._regions.Push(region);
    }
  }

  private void LeaveRegions(Statement jump) => this.LeaveRegions(exits => exits.Statements.Contains(jump));

  /// <summary>
  /// Behind the cleanup: sends each jump that came through it on, and falls through for none. The slot
  /// is cleared in front of <paramref name="entry"/>, where the TRY begins, and not here: an error in
  /// the cleanup never comes by.
  /// </summary>
  private void DispatchLeaving(LeaveSwitch leave, IrInstruction entry) {
    if (leave.Slot is not { } slot)
      return;
    entry.Parent!.InsertBefore(new IrStore(new IrConstantInt(IrType.I16, 0), slot), entry);
    if (this.Terminated)
      return;
    var number = this._b.Load(IrType.I16, slot);
    for (var i = 0; i < leave.GoesOn.Count; ++i) {
      var stays = this.NewBlock("try.stays");
      this._b.CondBr(this._b.Cmp(IrCmpPred.Eq, number, new IrConstantInt(IrType.I16, i + 1)), leave.GoesOn[i], stays);
      this._b.Position(stays);
    }
  }
}
