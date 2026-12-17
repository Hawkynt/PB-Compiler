using PowerBasic.Compiler.Hir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Ir;

public sealed partial class IrLowering {

  private const int _EVENT_OFF = 0, _EVENT_ON = 1, _EVENT_STOP = 2;
  private const double _SECONDS_PER_DAY = 86400;
  private readonly Dictionary<string, int> _timerTargets = new(StringComparer.OrdinalIgnoreCase);
  private IrValue? _timerTarget;
  private IrValue? _timerMode;
  private IrValue? _timerDepth;
  private IrValue? _timerActive;
  private IrValue? _timerPending;
  private IrValue? _timerInterval;
  private IrValue? _timerStart;
  private IrValue? _timerElapsed;
  private bool _eventPolling = true;
  private IrBasicBlock? _sharedEventPoll;
  private IrValue? _pollResumeStack;
  private readonly List<IrBasicBlock> _pollContinuations = [];

  private bool UsesMicrosoftEventRearm => this._model.EffectiveDialect.Family() == DialectFamily.Microsoft;

  private bool CancelsEventTrap(OnEventStmt registration)
    => registration.Target == "0" && this.UsesMicrosoftEventRearm;

  private void SetupEventTraps(IReadOnlyList<HirStatement> body) {
    if (!this._isMain && this._moduleEventRegistrations is not null)
      return; // Microsoft-family procedures register against the module's cells.
    var registrations = this._moduleEventRegistrations ?? CollectEventRegistrations(body);
    // The existing trap-control-flow barrier also protects event GOSUB continuations: smoke
    // tests exposed wrong return destinations after the optimizing middle end. Keep the affected
    // bodies conservative until the return-id/dispatch transformations are validated.
    if (registrations.Any(IsSupportedEventRegistration))
      this._fn.HasErrorHandler = true;
    this.SetupIndexedEventTraps(registrations);
    foreach (var (label, id) in this.EventTargets(registrations, "TIMER", implicitIndex: false))
      this._timerTargets.Add(label, id);
    if (!registrations.Any(r => r.EventKind == "TIMER" && r.Index is not null))
      return;

    this._timerTarget = this.NewEventStateSlot(IrType.I32, "timer.target");
    this._timerMode = this.NewEventStateSlot(IrType.I32, "timer.mode");
    this._timerDepth = this.NewEventSlot(IrType.I32, "timer.depth", IrBuilder.ConstI32(0));
    this._timerActive = this._isModuleEventDispatcher ? this.NewEventStateSlot(IrType.I32, "timer.active") : null;
    this._timerPending = this.NewEventStateSlot(IrType.I32, "timer.pending");
    this._timerInterval = this.NewEventStateSlot(IrType.F64, "timer.interval");
    this._timerStart = this.NewEventStateSlot(IrType.F64, "timer.start");
    this._timerElapsed = this.NewEventStateSlot(IrType.F64, "timer.elapsed");
  }

  private IrValue NewEventSlot(IrType type, string name, IrValue initial) {
    var slot = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(type) { Name = name });
    this._b.Store(initial, slot);
    return slot;
  }

  private IrValue ReadEventClock() => this._b.Call(IrType.F64, this.RuntimeFn("rt_timer", IrType.F64));

  private void RegisterTimer(OnEventStmt registration) {
    var target = this._timerTarget ?? (this._moduleEventRegistrations is not null
      ? this.ModuleEventCell("timer.target") : null);
    if (registration.Index is not { } index || target is null)
      return;
    var pending = (this._timerPending ?? this.ModuleEventCell("timer.pending"))!;
    var mode = (this._timerMode ?? this.ModuleEventCell("timer.mode"))!;
    var intervalCell = (this._timerInterval ?? this.ModuleEventCell("timer.interval"))!;
    var start = (this._timerStart ?? this.ModuleEventCell("timer.start"))!;
    var elapsedCell = (this._timerElapsed ?? this.ModuleEventCell("timer.elapsed"))!;
    var interval = this.Coerce(this.LowerExpr(index), this._model.TypeOf(index), PbType.Double);
    var positive = this._b.Cmp(IrCmpPred.Fogt, interval, IrBuilder.ConstFloat(IrType.F64, 0));
    var withinDay = this._b.Cmp(IrCmpPred.Fole, interval, IrBuilder.ConstFloat(IrType.F64, _SECONDS_PER_DAY));
    this.RaiseWhen(this._b.Xor(this._b.And(positive, withinDay), IrBuilder.ConstBool(true)), 5, "timer.interval");
    this._b.Store(IrBuilder.ConstI32(0), pending);
    this._b.Store(IrBuilder.ConstFloat(IrType.F64, 0), elapsedCell);
    if (this.CancelsEventTrap(registration)) {
      this._b.Store(IrBuilder.ConstI32(0), target);
      this._b.Store(IrBuilder.ConstI32(_EVENT_OFF), mode);
      return;
    }
    var targets = this._timerTarget is not null ? this._timerTargets
      : this.EventTargets(this._moduleEventRegistrations!, "TIMER", implicitIndex: false);
    this._b.Store(interval, intervalCell);
    this._b.Store(IrBuilder.ConstI32(targets[registration.Target]), target);
    this._b.Store(this.ReadEventClock(), start);
  }

  private void ControlTimer(EventControlStmt control) {
    var modeCell = this._timerMode ?? this.ModuleEventCell("timer.mode");
    if (modeCell is null || control.Index is not null)
      return;
    var pendingCell = (this._timerPending ?? this.ModuleEventCell("timer.pending"))!;
    var startCell = (this._timerStart ?? this.ModuleEventCell("timer.start"))!;
    var elapsedCell = (this._timerElapsed ?? this.ModuleEventCell("timer.elapsed"))!;
    var mode = control.Mode switch {
      "ON" => _EVENT_ON,
      "OFF" => _EVENT_OFF,
      "STOP" => _EVENT_STOP,
      _ => -1,
    };
    if (mode < 0)
      return;
    if (mode == _EVENT_OFF) {
      this._b.Store(IrBuilder.ConstI32(0), pendingCell);
      this._b.Store(IrBuilder.ConstFloat(IrType.F64, 0), elapsedCell);
    } else {
      var restart = this.NewBlock("timer.restart");
      var next = this.NewBlock("timer.control");
      this._b.CondBr(this._b.Cmp(IrCmpPred.Eq, this._b.Load(IrType.I32, modeCell),
        IrBuilder.ConstI32(_EVENT_OFF)), restart, next);
      this._b.Position(restart);
      this._b.Store(this.ReadEventClock(), startCell);
      this._b.Store(IrBuilder.ConstFloat(IrType.F64, 0), elapsedCell);
      this._b.Br(next);
      this._b.Position(next);
    }
    this._b.Store(IrBuilder.ConstI32(mode), modeCell);
  }

  // The return depth identifies the event's own GOSUB even while its handler calls ordinary subroutines.
  private void ReleaseEventTrap(IrValue sp) {
    this.ReleaseIndexedTrap(this._keyTraps, sp);
    this.ReleaseIndexedTrap(this._comTraps, sp);
    this.ReleaseIndexedTrap(this._userTraps, sp);
    this.ReleaseIndexedTrap(this._penTraps, sp);
    this.ReleaseIndexedTrap(this._strigTraps, sp);
    if (this._timerDepth is null)
      return;
    this.ReleaseTrapDepth(this._timerDepth, this._timerActive, this._timerMode!, sp);
  }

  private bool HasLocalEventPolling => this._timerTarget is not null || this._keyTraps is not null
    || this._comTraps is not null || this._userTraps is not null || this._penTraps is not null || this._strigTraps is not null;

  // A shared poll's continuation switch adds CFG edges around the original definitions.
  // Persist values that must survive a polling boundary in the activation's frame.
  private IrValue? CaptureAcrossEventPoll(IrValue value, string name) {
    if (!this.HasLocalEventPolling || value is not IrInstruction)
      return null;
    var slot = this._entry.InsertAt(this._entryAllocaCount++, new IrAlloca(value.Type) { Name = name });
    this._b.Store(value, slot);
    return slot;
  }

  private IrValue ReloadAcrossEventPoll(IrValue value, IrValue? slot)
    => slot is null ? value : this._b.Load(value.Type, slot);

  private void PollEventTraps() {
    if (!this._eventPolling)
      return;
    if (!this._isModuleEventDispatcher && this._moduleEventDispatcher is { } dispatcher)
      this._b.Call(IrType.Void, dispatcher, IrBuilder.ConstInt(IrType.I16, 1));
    if (!this.HasLocalEventPolling)
      return;

    // Each event handler occupies a deeper GOSUB level than its interrupted poll.
    // The continuation at the previous depth therefore survives nested polling without
    // using another BASIC GOSUB stack entry.
    this._sharedEventPoll ??= this.NewBlock("event.poll.shared");
    this._pollResumeStack ??= this._entry.InsertAt(this._entryAllocaCount++,
      new IrAlloca(IrType.I32) { Count = GosubStackDepth + 1, Name = "event.poll.resume" });
    var depth = this._b.Load(IrType.I32, this._gosubSp!);
    this.RaiseWhen(this._b.Cmp(IrCmpPred.Ugt, depth, IrBuilder.ConstI32(GosubStackDepth)), 28, "event.poll.depth");
    var continuation = this.NewBlock("event.poll.cont");
    this._pollContinuations.Add(continuation);
    this._b.Store(IrBuilder.ConstI32(this._pollContinuations.Count),
      this._b.Gep(this._pollResumeStack, depth, IrType.I32));
    this._b.Br(this._sharedEventPoll);
    this._b.Position(continuation);
  }

  private void FinishEventPolling() {
    if (this._sharedEventPoll is not { } poll)
      return;
    var saved = this._b.Block!;
    this._b.Position(poll);
    this.EmitEventPoll();
    var depth = this._b.Load(IrType.I32, this._gosubSp!);
    var resume = this._b.Load(IrType.I32, this._b.Gep(this._pollResumeStack!, depth, IrType.I32));
    var invalid = this.NewBlock("event.poll.invalid");
    var dispatch = this._b.Switch(resume, invalid);
    for (var i = 0; i < this._pollContinuations.Count; ++i)
      dispatch.AddCase(i + 1, this._pollContinuations[i]);
    this._b.Position(invalid);
    this._b.Unreachable();
    this._b.Position(saved);
  }

  private void EmitEventPoll() {
    this.PollKeyTraps();
    this.PollComTraps();
    this.PollUserTraps();
    this.PollPenTraps();
    this.PollStrigTraps();
    if (this._timerTarget is null || this._timerTargets.Count == 0)
      return;

    var check = this.NewBlock("timer.check");
    var ready = this.NewBlock("timer.ready");
    var dispatch = this.NewBlock("timer.dispatch");
    var next = this.NewBlock("timer.next");
    var target = this._b.Load(IrType.I32, this._timerTarget);
    var mode = this._b.Load(IrType.I32, this._timerMode!);
    var armed = this._b.Cmp(IrCmpPred.Eq, mode, IrBuilder.ConstI32(_EVENT_ON));
    var watching = this._b.Cmp(IrCmpPred.Ne, mode, IrBuilder.ConstI32(_EVENT_OFF));
    var registered = this._b.Cmp(IrCmpPred.Ne, target, IrBuilder.ConstI32(0));
    var idle = this._b.Cmp(IrCmpPred.Eq, this._b.Load(IrType.I32, this._timerActive ?? this._timerDepth!), IrBuilder.ConstI32(0));
    this._b.CondBr(this._b.And(watching, registered), check, next);

    this._b.Position(check);
    var now = this.ReadEventClock();
    var elapsed = this._b.Binary(IrBinaryOp.FSub, now, this._b.Load(IrType.F64, this._timerStart!));
    var wrapped = this._b.Cmp(IrCmpPred.Folt, elapsed, IrBuilder.ConstFloat(IrType.F64, 0));
    elapsed = this._b.Binary(IrBinaryOp.FAdd, elapsed,
      this._b.Select(wrapped, IrBuilder.ConstFloat(IrType.F64, _SECONDS_PER_DAY), IrBuilder.ConstFloat(IrType.F64, 0)));
    // Keep successive deltas, not just the modulo-day distance from registration. A full
    // day can have elapsed even if the current time of day equals the initial sample.
    this._b.Store(now, this._timerStart!);
    var total = this._b.Binary(IrBinaryOp.FAdd, this._b.Load(IrType.F64, this._timerElapsed!), elapsed);
    var interval = this._b.Load(IrType.F64, this._timerInterval!);
    var expired = this._b.Cmp(IrCmpPred.Foge, total, interval);
    this._b.Store(this._b.Select(expired, interval, total), this._timerElapsed!);
    var pending = this._b.Cmp(IrCmpPred.Ne, this._b.Load(IrType.I32, this._timerPending!), IrBuilder.ConstI32(0));
    var occurred = this._b.Or(expired, pending);
    this._b.Store(this._b.ZExt(occurred, IrType.I32), this._timerPending!);
    this._b.CondBr(occurred, ready, next);

    this._b.Position(ready);
    this._b.CondBr(this._b.And(armed, idle), dispatch, next);

    this._b.Position(dispatch);
    if (this.UsesMicrosoftEventRearm)
      this._b.Store(IrBuilder.ConstI32(_EVENT_STOP), this._timerMode!);
    this._b.Store(IrBuilder.ConstI32(0), this._timerPending!);
    this._b.Store(IrBuilder.ConstFloat(IrType.F64, 0), this._timerElapsed!);
    var sp = this._b.Load(IrType.I32, this._gosubSp!);
    this.RaiseWhen(this._b.Cmp(IrCmpPred.Sge, sp, IrBuilder.ConstI32(GosubStackDepth)), 28, "timer.stack");
    this._b.Store(this._b.Add(sp, IrBuilder.ConstI32(1)), this._timerDepth!);
    if (this._timerActive is { } active)
      this._b.Store(this.ModuleEventOwner(), active);
    var id = ++this._gosubSeq;
    var selection = this._b.Switch(target, next);
    foreach (var (label, value) in this._timerTargets)
      selection.AddCase(value, this.GosubArm(label, this._labels[label], id));
    this._gosubConts.Add((id, next));
    this._b.Position(next);
  }
}
