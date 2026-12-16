using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private IrValue TakeUserSignal()
    => this._b.Call(IrType.I16, this.RuntimeFn("rt_event_uevent_take", IrType.I16));

  private void RegisterUserTrap(OnEventStmt registration) {
    if ((this._userTraps ?? this.ModuleRegistrationView(registration)) is not { } traps)
      return;
    this.TakeUserSignal();
    this.RegisterIndexedTrap(traps, registration);
  }

  private void ControlUserTrap(EventControlStmt control) {
    if ((this._userTraps ?? this.ModuleIndexedControl("uevent", 1, implicitIndex: true)) is not { } traps)
      return;
    if (control.Mode == "OFF")
      this.TakeUserSignal();
    else if (control.Mode is "ON" or "STOP")
      this.LatchUserSignal(traps);
    this.ControlIndexedTrap(traps, control, allowAll: false);
  }

  private void PollUserTraps() {
    if (this._userTraps is not { } traps)
      return;
    this.LatchUserSignal(traps);
    this.DispatchPendingIndexedTrap(traps);
  }

  private void LatchUserSignal(IndexedEventTraps traps) {
    var key = IrBuilder.ConstI32(1);
    var signaled = this._b.Cmp(IrCmpPred.Ne, this.TakeUserSignal(), IrBuilder.ConstInt(IrType.I16, 0));
    var latch = this._b.And(signaled, this.IsWatching(traps, key));
    var pending = this._b.Cmp(IrCmpPred.Ne, this.ReadEventCell(traps.Pending, key), IrBuilder.ConstI32(0));
    this._b.Store(this._b.ZExt(this._b.Or(latch, pending), IrType.I32), this.EventCell(traps.Pending, key));
  }
}
