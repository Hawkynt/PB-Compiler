namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private void PollPenTraps() {
    if (this._penTraps is not { } traps)
      return;
    var key = IrBuilder.ConstI32(1);
    var check = this.NewBlock("pen.check");
    var next = this.NewBlock("pen.latched");
    this._b.CondBr(this.IsWatching(traps, key), check, next);
    this._b.Position(check);
    var result = this._b.Call(IrType.I16, this.RuntimeFn("rt_event_pen_ready", IrType.I16));
    var ready = this._b.Cmp(IrCmpPred.Ne, result, IrBuilder.ConstInt(IrType.I16, 0));
    this.LatchObservedLevel(traps, key, ready);
    this._b.Br(next);
    this._b.Position(next);
    this.DispatchPendingIndexedTrap(traps);
  }

  private void PollStrigTraps() {
    if (this._strigTraps is not { } traps)
      return;
    IrValue watching = IrBuilder.ConstBool(false);
    for (var slot = 1; slot <= traps.Count; ++slot)
      watching = this._b.Or(watching, this.IsWatching(traps, IrBuilder.ConstI32(slot)));
    var check = this.NewBlock("strig.check");
    var next = this.NewBlock("strig.latched");
    this._b.CondBr(watching, check, next);
    this._b.Position(check);
    var result = this._b.Call(IrType.I16, this.RuntimeFn("rt_event_strig_mask", IrType.I16));
    int[] masks = [0x10, 0x40, 0x20, 0x80];
    for (var slot = 1; slot <= traps.Count; ++slot) {
      var key = IrBuilder.ConstI32(slot);
      var pressed = this._b.Cmp(IrCmpPred.Ne,
        this._b.And(result, IrBuilder.ConstInt(IrType.I16, masks[slot - 1])), IrBuilder.ConstInt(IrType.I16, 0));
      this.LatchObservedLevel(traps, key, this._b.And(pressed, this.IsWatching(traps, key)));
    }
    this._b.Br(next);
    this._b.Position(next);
    this.DispatchPendingIndexedTrap(traps);
  }
}
