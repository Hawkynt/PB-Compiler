namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private void PollComTraps() {
    if (this._comTraps is not { } traps)
      return;
    for (var port = 1; port <= traps.Count; ++port)
      this.LatchCom(traps, port);
    this.DispatchPendingIndexedTrap(traps);
  }

  // A continuously ready port is one observed event; status polling must not drain the byte.
  private void LatchCom(IndexedEventTraps traps, int port) {
    var key = IrBuilder.ConstI32(port);
    var check = this.NewBlock("com.check");
    var next = this.NewBlock("com.latched");
    this._b.CondBr(this.IsWatching(traps, key), check, next);
    this._b.Position(check);
    var result = this._b.Call(IrType.I16, this.RuntimeFn("rt_event_com_ready", IrType.I16, IrType.I16),
      IrBuilder.ConstInt(IrType.I16, port));
    var ready = this._b.Cmp(IrCmpPred.Ne, result, IrBuilder.ConstInt(IrType.I16, 0));
    this.LatchObservedLevel(traps, key, ready);
    this._b.Br(next);
    this._b.Position(next);
  }

  private void LatchObservedLevel(IndexedEventTraps traps, IrValue key, IrValue ready) {
    var last = this._b.Cmp(IrCmpPred.Ne, this.ReadEventCell(traps.Observed!, key), IrBuilder.ConstI32(0));
    var rising = this._b.And(ready, this._b.Xor(last, IrBuilder.ConstBool(true)));
    var pending = this._b.Cmp(IrCmpPred.Ne, this.ReadEventCell(traps.Pending, key), IrBuilder.ConstI32(0));
    this._b.Store(this._b.ZExt(this._b.Or(rising, pending), IrType.I32), this.EventCell(traps.Pending, key));
    this._b.Store(this._b.ZExt(ready, IrType.I32), this.EventCell(traps.Observed!, key));
  }
}
