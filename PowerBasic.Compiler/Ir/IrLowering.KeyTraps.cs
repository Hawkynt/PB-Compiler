using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private bool UsesEnhancedKeyTraps => this._model.EffectiveDialect is
    Dialect.Qb45 or Dialect.Qbasic or Dialect.Pds70 or Dialect.Pds71;

  private int PredefinedKeyTrapCount => this.UsesEnhancedKeyTraps ? 16 : 14;

  private IrValue EnhancedKeyEventIndex(IrValue key, bool allowAll) {
    var extended = this._b.Or(this._b.Cmp(IrCmpPred.Eq, key, IrBuilder.ConstI32(30)),
      this._b.Cmp(IrCmpPred.Eq, key, IrBuilder.ConstI32(31)));
    IrValue ordinary = this._b.Cmp(IrCmpPred.Ule, key, IrBuilder.ConstI32(14));
    if (!allowAll)
      ordinary = this._b.And(ordinary, this._b.Cmp(IrCmpPred.Ne, key, IrBuilder.ConstI32(0)));
    this.RaiseWhen(this._b.Xor(this._b.Or(ordinary, extended), IrBuilder.ConstBool(true)), 5, "key.index");
    // Internal slots 15 and 16 correspond to public key numbers 30 and 31 only.
    return this._b.Select(extended, this._b.Sub(key, IrBuilder.ConstI32(15)), key);
  }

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
    var peekName = this.UsesEnhancedKeyTraps ? "rt_event_key_peek_enhanced" : "rt_event_key_peek";
    var peek = this._b.Call(IrType.I16, this.RuntimeFn(peekName, IrType.I16));
    var key = this._b.ZExt(peek, IrType.I32);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, key, IrBuilder.ConstI32(0)), inspect, next);
    this._b.Position(inspect);
    this._b.CondBr(this.IsWatching(traps, key), consume, next);
    this._b.Position(consume);
    var takeName = this.UsesEnhancedKeyTraps ? "rt_event_key_take_enhanced" : "rt_event_key_take";
    this._b.Call(IrType.Void, this.RuntimeFn(takeName, IrType.Void));
    this._b.Store(IrBuilder.ConstI32(1), this.EventCell(traps.Pending, key));
    this._b.Br(next);
    this._b.Position(next);
  }
}
