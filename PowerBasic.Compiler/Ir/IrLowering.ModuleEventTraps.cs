using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private IrFunction? _moduleEventDispatcher;
  private bool _isModuleEventDispatcher;

  private static bool HasModuleEventRegistrations(SemanticModel model, IReadOnlyList<HirStatement> body)
    => AstWalker.DescendantNodes(body.Select(s => s.BoundSource).ToArray()).OfType<OnEventStmt>()
      .Any(r => (r.Target != "0" || model.EffectiveDialect.Family() != DialectFamily.Microsoft)
        && (r.Index is not null && r.EventKind is ("TIMER" or "KEY" or "COM" or "STRIG")
          || r.Index is null && r.EventKind is ("UEVENT" or "PEN")));

  // This is one callable body with two entries. The poll-only invocation cannot execute the
  // initialization or main continuation; its event GOSUBs return to its own poll continuation.
  private void EmitModuleEventEntry() {
    var polling = this.NewBlock("event.entry");
    var normal = this.NewBlock("main.body");
    this._b.CondBr(this.IsPollOnly(), polling, normal);
    this._b.Position(polling);
    this.PollEventTraps();
    this._b.Ret();
    this._b.Position(normal);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_event_unwind_arm", IrType.Void));
  }

  private IrValue IsPollOnly() => this._b.Cmp(IrCmpPred.Ne, this._fn.Parameters[0], IrBuilder.ConstInt(IrType.I16, 0));

  private IrValue NewEventStateSlot(IrType type, string name) {
    if (this._isModuleEventDispatcher)
      return this._module!.AddGlobal(new IrGlobalVariable(".event." + name, type));
    return this.NewEventSlot(type, name, type == IrType.F64
      ? IrBuilder.ConstFloat(IrType.F64, 0) : IrBuilder.ConstI32(0));
  }

  private IrGlobalVariable? ModuleEventCell(string name)
    => this._moduleEventDispatcher is not null && !this._isModuleEventDispatcher
      ? this._module!.FindGlobal(".event." + name) : null;

  // A control-only view has no return stack or local handler target table. The registering
  // body's dispatcher remains the sole owner of those. Do not use this view to poll or dispatch.
  private IndexedEventTraps? ModuleIndexedControl(string kind, int count, bool implicitIndex = false) {
    if (this.ModuleEventCell(kind + ".mode") is not { } mode)
      return null;
    return new IndexedEventTraps(kind, count, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
      this.ModuleEventCell(kind + ".target")!, mode, this.ModuleEventCell(kind + ".pending")!,
      null, null, this.ModuleEventCell(kind + ".observed"), implicitIndex);
  }

  private IrValue OwnsTrapDepth(IrValue depthCell, IrValue sp) {
    var depth = this._b.Load(IrType.I32, depthCell);
    return this._b.And(this._b.Cmp(IrCmpPred.Eq, depth, sp),
      this._b.Cmp(IrCmpPred.Ne, depth, IrBuilder.ConstI32(0)));
  }

  private void RearmStoppedEvent(IrValue modeCell, IrValue release) {
    if (!this.UsesMicrosoftEventRearm)
      return;
    var mode = this._b.Load(IrType.I32, modeCell);
    var stopped = this._b.Cmp(IrCmpPred.Eq, mode, IrBuilder.ConstI32(_EVENT_STOP));
    this._b.Store(this._b.Select(this._b.And(release, stopped), IrBuilder.ConstI32(_EVENT_ON), mode), modeCell);
  }

  private void ReleaseTrapDepth(IrValue depthCell, IrValue? activeCell, IrValue modeCell, IrValue sp) {
    var release = this.OwnsTrapDepth(depthCell, sp);
    this.RearmStoppedEvent(modeCell, release);
    this._b.Store(this._b.Select(release, IrBuilder.ConstI32(0), this._b.Load(IrType.I32, depthCell)), depthCell);
    if (activeCell is not null)
      this._b.Store(this._b.Select(release, IrBuilder.ConstI32(0), this._b.Load(IrType.I32, activeCell)), activeCell);
  }

  // 1 identifies an event on the original module frame; 2 identifies a poll-only
  // activation which a nonlocal return will abandon.
  private IrValue ModuleEventOwner() => this._b.Select(this.IsPollOnly(), IrBuilder.ConstI32(2), IrBuilder.ConstI32(1));

  private void ClearAbandonedEventOwner(IrValue cell, IrValue modeCell) {
    var owner = this._b.Load(IrType.I32, cell);
    var abandoned = this._b.Cmp(IrCmpPred.Eq, owner, IrBuilder.ConstI32(2));
    this.RearmStoppedEvent(modeCell, abandoned);
    this._b.Store(this._b.Select(abandoned, IrBuilder.ConstI32(0), owner), cell);
  }

  private void CheckCrossProcedureEventReturn(IrValue sp, IrBasicBlock target) {
    if (!this._isModuleEventDispatcher)
      return;
    IrValue eventReturn = IrBuilder.ConstBool(false);
    if (this._timerDepth is { } timer)
      eventReturn = this.OwnsTrapDepth(timer, sp);
    foreach (var traps in new[] { this._keyTraps, this._comTraps, this._userTraps, this._penTraps, this._strigTraps })
      if (traps is { Depth: { } depths })
        for (var key = 1; key <= traps.Count; ++key)
          eventReturn = this._b.Or(eventReturn, this.OwnsTrapDepth(this.EventCell(depths, IrBuilder.ConstI32(key)), sp));
    var unwind = this.NewBlock("event.nonlocal.return");
    var local = this.NewBlock("event.local.return");
    this._b.CondBr(this._b.And(this.IsPollOnly(), eventReturn), unwind, local);
    this._b.Position(unwind);
    if (this._timerActive is { } timerActive)
      this.ClearAbandonedEventOwner(timerActive, this._timerMode!);
    foreach (var traps in new[] { this._keyTraps, this._comTraps, this._userTraps, this._penTraps, this._strigTraps })
      if (traps is { Active: { } active })
        for (var key = 1; key <= traps.Count; ++key) {
          var index = IrBuilder.ConstI32(key);
          this.ClearAbandonedEventOwner(this.EventCell(active, index), this.EventCell(traps.Mode, index));
        }
    // As with EXIT FAR, this intrinsic never returns; the target belongs to the original
    // activation of this same function, not to the temporary poll-only frame.
    this._b.Call(IrType.Void, this.RuntimeFn("rt_event_unwind_go", IrType.Void, IrType.Ptr),
      new IrBlockAddress(target));
    this._b.Unreachable();
    this._b.Position(local);
  }
}
