using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private const int _KEY_COUNT = 14;
  private readonly Dictionary<string, int> _keyTargets = new(StringComparer.OrdinalIgnoreCase);
  private IrValue? _keyTarget;
  private IrValue? _keyMode;
  private IrValue? _keyPending;
  private IrValue? _keyDepth;
  private IrValue? _keyScan;

  private void SetupKeyTraps(IEnumerable<OnEventStmt> registrations) {
    foreach (var registration in registrations)
      if (registration.EventKind == "KEY" && registration.Index is not null)
        this._keyTargets.TryAdd(registration.Target, this._keyTargets.Count + 1);
    if (this._keyTargets.Count == 0)
      return;

    this._keyTarget = this.NewKeyArray("key.target");
    this._keyMode = this.NewKeyArray("key.mode");
    this._keyPending = this.NewKeyArray("key.pending");
    this._keyDepth = this.NewKeyArray("key.depth");
    this._keyScan = this.NewTimerSlot(IrType.I32, "key.scan", IrBuilder.ConstI32(1));
  }

  private IrValue NewKeyArray(string name) {
    var array = this._entry.InsertAt(this._entryAllocaCount++,
      new IrAlloca(IrType.I32) { Count = _KEY_COUNT + 1, Name = name });
    this._b.Call(IrType.Void, this.RuntimeFn("llvm.memset.p0.i32", IrType.Void, IrType.Ptr, IrType.I8,
      IrType.I32, IrType.I1), array, IrBuilder.ConstInt(IrType.I8, 0), IrBuilder.ConstI32(4 * (_KEY_COUNT + 1)),
      IrBuilder.ConstBool(false));
    return array;
  }

  private IrValue KeyCell(IrValue array, IrValue key) => this._b.Gep(array, key, IrType.I32);
  private IrValue ReadKeyCell(IrValue array, IrValue key) => this._b.Load(IrType.I32, this.KeyCell(array, key));

  private IrValue KeyIndex(Expression expression, bool allowAll) {
    var key = this.WordArg(expression);
    var invalid = this._b.Cmp(IrCmpPred.Ugt, key, IrBuilder.ConstI32(_KEY_COUNT));
    IrValue bad = invalid;
    if (!allowAll)
      bad = this._b.Or(bad, this._b.Cmp(IrCmpPred.Eq, key, IrBuilder.ConstI32(0)));
    this.RaiseWhen(bad, 5, "key.index");
    return key;
  }

  private void RegisterKey(OnEventStmt registration) {
    if (this._keyTarget is null || registration.Index is not { } expression)
      return;
    var key = this.KeyIndex(expression, false);
    this._b.Store(IrBuilder.ConstI32(this._keyTargets[registration.Target]), this.KeyCell(this._keyTarget, key));
    this._b.Store(IrBuilder.ConstI32(0), this.KeyCell(this._keyPending!, key));
  }

  private void ControlKey(EventControlStmt control) {
    if (this._keyMode is null || control.Index is not { } expression)
      return;
    var mode = control.Mode switch {
      "ON" => _TIMER_ON,
      "OFF" => _TIMER_OFF,
      "STOP" => _TIMER_STOP,
      _ => -1,
    };
    if (mode < 0)
      return;
    var key = this.KeyIndex(expression, true);
    var all = this.NewBlock("key.all");
    var single = this.NewBlock("key.single");
    var next = this.NewBlock("key.control");
    this._b.CondBr(this._b.Cmp(IrCmpPred.Eq, key, IrBuilder.ConstI32(0)), all, single);
    this._b.Position(all);
    for (var k = 1; k <= _KEY_COUNT; ++k)
      this.SetKeyMode(IrBuilder.ConstI32(k), mode);
    this._b.Br(next);
    this._b.Position(single);
    this.SetKeyMode(key, mode);
    this._b.Br(next);
    this._b.Position(next);
  }

  private void SetKeyMode(IrValue key, int mode) {
    this._b.Store(IrBuilder.ConstI32(mode), this.KeyCell(this._keyMode!, key));
    if (mode == _TIMER_OFF)
      this._b.Store(IrBuilder.ConstI32(0), this.KeyCell(this._keyPending!, key));
  }

  private void ReleaseKeyTrap(IrValue sp) {
    if (this._keyDepth is null)
      return;
    for (var k = 1; k <= _KEY_COUNT; ++k) {
      var cell = this.KeyCell(this._keyDepth, IrBuilder.ConstI32(k));
      var depth = this._b.Load(IrType.I32, cell);
      this._b.Store(this._b.Select(this._b.Cmp(IrCmpPred.Eq, depth, sp), IrBuilder.ConstI32(0), depth), cell);
    }
  }

  private void PollKeyTraps() {
    if (this._keyTarget is null)
      return;
    this.LatchKey();
    this.DispatchPendingKey();
  }

  private void LatchKey() {
    var inspect = this.NewBlock("key.inspect");
    var consume = this.NewBlock("key.consume");
    var next = this.NewBlock("key.latched");
    var peek = this._b.Call(IrType.I16, this.RuntimeFn("rt_event_key_peek", IrType.I16));
    var key = this._b.ZExt(peek, IrType.I32);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ne, key, IrBuilder.ConstI32(0)), inspect, next);
    this._b.Position(inspect);
    var watching = this._b.Cmp(IrCmpPred.Ne, this.ReadKeyCell(this._keyMode!, key), IrBuilder.ConstI32(_TIMER_OFF));
    var registered = this._b.Cmp(IrCmpPred.Ne, this.ReadKeyCell(this._keyTarget!, key), IrBuilder.ConstI32(0));
    this._b.CondBr(this._b.And(watching, registered), consume, next);
    this._b.Position(consume);
    this._b.Call(IrType.Void, this.RuntimeFn("rt_event_key_take", IrType.Void));
    this._b.Store(IrBuilder.ConstI32(1), this.KeyCell(this._keyPending!, key));
    this._b.Br(next);
    this._b.Position(next);
  }

  private void DispatchPendingKey() {
    var scan = this.NewBlock("key.scan");
    var inspect = this.NewBlock("key.pending");
    var advance = this.NewBlock("key.advance");
    var dispatch = this.NewBlock("key.dispatch");
    var next = this.NewBlock("key.next");
    this._b.Store(IrBuilder.ConstI32(1), this._keyScan!);
    this._b.Br(scan);
    this._b.Position(scan);
    var key = this._b.Load(IrType.I32, this._keyScan!);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ule, key, IrBuilder.ConstI32(_KEY_COUNT)), inspect, next);
    this._b.Position(inspect);
    var armed = this._b.Cmp(IrCmpPred.Eq, this.ReadKeyCell(this._keyMode!, key), IrBuilder.ConstI32(_TIMER_ON));
    var pending = this._b.Cmp(IrCmpPred.Ne, this.ReadKeyCell(this._keyPending!, key), IrBuilder.ConstI32(0));
    var idle = this._b.Cmp(IrCmpPred.Eq, this.ReadKeyCell(this._keyDepth!, key), IrBuilder.ConstI32(0));
    this._b.CondBr(this._b.And(this._b.And(armed, pending), idle), dispatch, advance);
    this._b.Position(advance);
    this._b.Store(this._b.Add(key, IrBuilder.ConstI32(1)), this._keyScan!);
    this._b.Br(scan);
    this._b.Position(dispatch);
    this._b.Store(IrBuilder.ConstI32(0), this.KeyCell(this._keyPending!, key));
    var sp = this._b.Load(IrType.I32, this._gosubSp!);
    this.RaiseWhen(this._b.Cmp(IrCmpPred.Sge, sp, IrBuilder.ConstI32(GosubStackDepth)), 28, "key.stack");
    this._b.Store(this._b.Add(sp, IrBuilder.ConstI32(1)), this.KeyCell(this._keyDepth!, key));
    var id = ++this._gosubSeq;
    var selection = this._b.Switch(this.ReadKeyCell(this._keyTarget!, key), next);
    foreach (var (label, value) in this._keyTargets)
      selection.AddCase(value, this.GosubArm(label, this._labels[label], id));
    this._gosubConts.Add((id, next));
    this._b.Position(next);
  }
}
