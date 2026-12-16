using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private sealed record IndexedEventTraps(string Kind, int Count, Dictionary<string, int> Targets,
    IrValue Target, IrValue Mode, IrValue Pending, IrValue? Depth, IrValue? Scan, IrValue? Observed,
    bool ImplicitIndex, IrValue? Active = null);

  private IndexedEventTraps? _keyTraps;
  private IndexedEventTraps? _comTraps;
  private IndexedEventTraps? _userTraps;
  private IndexedEventTraps? _penTraps;
  private IndexedEventTraps? _strigTraps;

  private void SetupIndexedEventTraps(IReadOnlyList<OnEventStmt> registrations) {
    this._keyTraps = this.NewIndexedEventTraps(registrations, "KEY", this.PredefinedKeyTrapCount, false);
    this._comTraps = this.NewIndexedEventTraps(registrations, "COM", 2, true);
    this._userTraps = this.NewIndexedEventTraps(registrations, "UEVENT", 1, false, implicitIndex: true);
    this._penTraps = this.NewIndexedEventTraps(registrations, "PEN", 1, true, implicitIndex: true);
    this._strigTraps = this.NewIndexedEventTraps(registrations, "STRIG", 4, true);
  }

  private IndexedEventTraps? NewIndexedEventTraps(IEnumerable<OnEventStmt> registrations, string kind,
      int count, bool observeLevel, bool implicitIndex = false) {
    var targets = this.EventTargets(registrations, kind, implicitIndex);
    if (!registrations.Any(r => r.EventKind == kind && (r.Index is null) == implicitIndex))
      return null;

    var prefix = kind.ToLowerInvariant();
    return new IndexedEventTraps(prefix, count, targets,
      this.NewEventArray(prefix + ".target", count, shared: true), this.NewEventArray(prefix + ".mode", count, shared: true),
      this.NewEventArray(prefix + ".pending", count, shared: true), this.NewEventArray(prefix + ".depth", count),
      this.NewEventSlot(IrType.I32, prefix + ".scan", IrBuilder.ConstI32(1)),
      observeLevel ? this.NewEventArray(prefix + ".observed", count, shared: true) : null, implicitIndex,
      this._isModuleEventDispatcher ? this.NewEventArray(prefix + ".active", count, shared: true) : null);
  }

  private IrValue NewEventArray(string name, int count, bool shared = false) {
    if (shared && this._isModuleEventDispatcher)
      return this._module!.AddGlobal(new IrGlobalVariable(".event." + name, IrType.I32) { Count = count + 1 });
    var array = this._entry.InsertAt(this._entryAllocaCount++,
      new IrAlloca(IrType.I32) { Count = count + 1, Name = name });
    this._b.Call(IrType.Void, this.RuntimeFn("llvm.memset.p0.i32", IrType.Void, IrType.Ptr, IrType.I8,
      IrType.I32, IrType.I1), array, IrBuilder.ConstInt(IrType.I8, 0), IrBuilder.ConstI32(4 * (count + 1)),
      IrBuilder.ConstBool(false));
    return array;
  }

  private IrValue EventCell(IrValue array, IrValue key) => this._b.Gep(array, key, IrType.I32);
  private IrValue ReadEventCell(IrValue array, IrValue key) => this._b.Load(IrType.I32, this.EventCell(array, key));

  private IrValue EventIndex(IndexedEventTraps traps, Expression expression, bool allowAll) {
    var key = this.WordArg(expression);
    if (traps.Kind == "strig") {
      var odd = this._b.Cmp(IrCmpPred.Ne, this._b.And(key, IrBuilder.ConstI32(1)), IrBuilder.ConstI32(0));
      var outside = this._b.Cmp(IrCmpPred.Ugt, key, IrBuilder.ConstI32(6));
      this.RaiseWhen(this._b.Or(odd, outside), 5, "strig.index");
      return this._b.Add(this._b.Binary(IrBinaryOp.LShr, key, IrBuilder.ConstI32(1)), IrBuilder.ConstI32(1));
    }
    if (traps.Kind == "key" && this.UsesEnhancedKeyTraps)
      return this.EnhancedKeyEventIndex(key, allowAll);
    IrValue bad = this._b.Cmp(IrCmpPred.Ugt, key, IrBuilder.ConstI32(traps.Count));
    if (!allowAll)
      bad = this._b.Or(bad, this._b.Cmp(IrCmpPred.Eq, key, IrBuilder.ConstI32(0)));
    this.RaiseWhen(bad, 5, traps.Kind + ".index");
    return key;
  }

  private IrValue IsWatching(IndexedEventTraps traps, IrValue key) {
    var watching = this._b.Cmp(IrCmpPred.Ne, this.ReadEventCell(traps.Mode, key), IrBuilder.ConstI32(_EVENT_OFF));
    var registered = this._b.Cmp(IrCmpPred.Ne, this.ReadEventCell(traps.Target, key), IrBuilder.ConstI32(0));
    return this._b.And(watching, registered);
  }

  private void RegisterIndexedTrap(IndexedEventTraps? traps, OnEventStmt registration) {
    traps ??= this.ModuleRegistrationView(registration);
    if (traps is null || (registration.Index is null) != traps.ImplicitIndex)
      return;
    var key = registration.Index is { } expression ? this.EventIndex(traps, expression, false) : IrBuilder.ConstI32(1);
    if (this.CancelsEventTrap(registration)) {
      this._b.Store(IrBuilder.ConstI32(0), this.EventCell(traps.Target, key));
      this.SetIndexedMode(traps, key, _EVENT_OFF);
      return;
    }
    this._b.Store(IrBuilder.ConstI32(traps.Targets[registration.Target]), this.EventCell(traps.Target, key));
    this._b.Store(IrBuilder.ConstI32(0), this.EventCell(traps.Pending, key));
    if (traps.Observed is { } observed)
      this._b.Store(IrBuilder.ConstI32(0), this.EventCell(observed, key));
  }

  private void ControlIndexedTrap(IndexedEventTraps? traps, EventControlStmt control, bool allowAll) {
    if (traps is null || (control.Index is null) != traps.ImplicitIndex)
      return;
    var mode = control.Mode switch {
      "ON" => _EVENT_ON,
      "OFF" => _EVENT_OFF,
      "STOP" => _EVENT_STOP,
      _ => -1,
    };
    if (mode < 0)
      return;
    var key = control.Index is { } expression ? this.EventIndex(traps, expression, allowAll) : IrBuilder.ConstI32(1);
    if (!allowAll) {
      this.SetIndexedMode(traps, key, mode);
      return;
    }

    var all = this.NewBlock(traps.Kind + ".all");
    var single = this.NewBlock(traps.Kind + ".single");
    var next = this.NewBlock(traps.Kind + ".control");
    this._b.CondBr(this._b.Cmp(IrCmpPred.Eq, key, IrBuilder.ConstI32(0)), all, single);
    this._b.Position(all);
    this.ForEachEventIndex(traps, index => this.SetIndexedMode(traps, index, mode));
    this._b.Br(next);
    this._b.Position(single);
    this.SetIndexedMode(traps, key, mode);
    this._b.Br(next);
    this._b.Position(next);
  }

  private void SetIndexedMode(IndexedEventTraps traps, IrValue key, int mode) {
    this._b.Store(IrBuilder.ConstI32(mode), this.EventCell(traps.Mode, key));
    if (mode != _EVENT_OFF)
      return;
    this._b.Store(IrBuilder.ConstI32(0), this.EventCell(traps.Pending, key));
    if (traps.Observed is { } observed)
      this._b.Store(IrBuilder.ConstI32(0), this.EventCell(observed, key));
  }

  private void ReleaseIndexedTrap(IndexedEventTraps? traps, IrValue sp) {
    if (traps is null)
      return;
    this.ForEachEventIndex(traps, key => {
      var cell = this.EventCell(traps.Depth!, key);
      this.ReleaseTrapDepth(cell, traps.Active is { } active ? this.EventCell(active, key) : null,
        this.EventCell(traps.Mode, key), sp);
    });
  }

  // Emit bounded loops rather than multiplying the IR and register-allocation work by the
  // number of keys on every control or return path. These loops contain no polling or GOSUB.
  private void ForEachEventIndex(IndexedEventTraps traps, Action<IrValue> body) {
    if (traps.Count == 1) {
      body(IrBuilder.ConstI32(1));
      return;
    }
    var cursor = this.NewEventSlot(IrType.I32, traps.Kind + ".iterate", IrBuilder.ConstI32(1));
    var loop = this.NewBlock(traps.Kind + ".iterate.loop");
    var next = this.NewBlock(traps.Kind + ".iterate.done");
    this._b.Br(loop);
    this._b.Position(loop);
    var index = this._b.Load(IrType.I32, cursor);
    body(index);
    var successor = this._b.Add(index, IrBuilder.ConstI32(1));
    this._b.Store(successor, cursor);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ule, successor, IrBuilder.ConstI32(traps.Count)), loop, next);
    this._b.Position(next);
  }

  private void DispatchPendingIndexedTrap(IndexedEventTraps traps) {
    if (traps.Targets.Count == 0)
      return;
    var scan = this.NewBlock(traps.Kind + ".scan");
    var inspect = this.NewBlock(traps.Kind + ".pending");
    var advance = this.NewBlock(traps.Kind + ".advance");
    var dispatch = this.NewBlock(traps.Kind + ".dispatch");
    var next = this.NewBlock(traps.Kind + ".next");
    this._b.Store(IrBuilder.ConstI32(1), traps.Scan!);
    this._b.Br(scan);
    this._b.Position(scan);
    var key = this._b.Load(IrType.I32, traps.Scan!);
    this._b.CondBr(this._b.Cmp(IrCmpPred.Ule, key, IrBuilder.ConstI32(traps.Count)), inspect, next);
    this._b.Position(inspect);
    var armed = this._b.Cmp(IrCmpPred.Eq, this.ReadEventCell(traps.Mode, key), IrBuilder.ConstI32(_EVENT_ON));
    var pending = this._b.Cmp(IrCmpPred.Ne, this.ReadEventCell(traps.Pending, key), IrBuilder.ConstI32(0));
    var idle = this._b.Cmp(IrCmpPred.Eq, this.ReadEventCell(traps.Active ?? traps.Depth!, key), IrBuilder.ConstI32(0));
    this._b.CondBr(this._b.And(this._b.And(armed, pending), idle), dispatch, advance);
    this._b.Position(advance);
    this._b.Store(this._b.Add(key, IrBuilder.ConstI32(1)), traps.Scan!);
    this._b.Br(scan);
    this._b.Position(dispatch);
    if (this.UsesMicrosoftEventRearm)
      this._b.Store(IrBuilder.ConstI32(_EVENT_STOP), this.EventCell(traps.Mode, key));
    this._b.Store(IrBuilder.ConstI32(0), this.EventCell(traps.Pending, key));
    var sp = this._b.Load(IrType.I32, this._gosubSp!);
    this.RaiseWhen(this._b.Cmp(IrCmpPred.Sge, sp, IrBuilder.ConstI32(GosubStackDepth)), 28, traps.Kind + ".stack");
    this._b.Store(this._b.Add(sp, IrBuilder.ConstI32(1)), this.EventCell(traps.Depth!, key));
    if (traps.Active is { } active)
      this._b.Store(this.ModuleEventOwner(), this.EventCell(active, key));
    var id = ++this._gosubSeq;
    var selection = this._b.Switch(this.ReadEventCell(traps.Target, key), next);
    foreach (var (label, value) in traps.Targets)
      selection.AddCase(value, this.GosubArm(label, this._labels[label], id));
    this._gosubConts.Add((id, next));
    this._b.Position(next);
  }
}
