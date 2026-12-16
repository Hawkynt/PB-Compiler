namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private void PollKeyTraps() {
    if (this._keyTraps is not { } traps)
      return;
    this.LatchKey(traps);
    this.DispatchPendingIndexedTrap(traps);
  }

  private void LatchKey(IndexedEventTraps traps) {
    var inspect = this.NewBlock("key.inspect");
    var consume = this.NewBlock("key.consume");
    var next = this.NewBlock("key.latched");
    var peek = this._b.Call(IrType.I16, this.RuntimeFn("rt_event_key_peek", IrType.I16));
    var key = this._b.ZExt(peek, IrType.I32);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, key, IrBuilder.ConstI32(0)), inspect, next);
    this._b.Position(inspect);
    this._b.CondBr(this.IsWatching(traps, key), consume, next);
    this._b.Position(consume);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_event_key_take", IrType.Void));
    this._b.Store(IrBuilder.ConstI32(1), this.EventCell(traps.Pending, key));
    this._b.Br(next);
    this._b.Position(next);
  }
}
