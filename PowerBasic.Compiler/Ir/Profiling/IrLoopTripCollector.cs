using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Profiling;

/// <summary>
/// Collects completed pre-tested natural-loop invocations from ordered CFG edges of one function
/// activation. The caller owns trace delivery and creates independent collectors for recursive or
/// concurrent activations. Construct against the training IR before any CFG-changing transform.
/// </summary>
public sealed class IrLoopTripCollector {

  private enum EventKind { Enter, Latch, Exit }

  private sealed class Invocation(IrBasicBlock header) {
    public IrBasicBlock Header { get; } = header;
    public long? Trips { get; set; }
  }

  private readonly IrFunction _function;
  private readonly IrProfile _profile;
  private readonly List<Invocation> _invocations = [];
  private readonly Dictionary<(IrBasicBlock Source, IrBasicBlock Target),
    List<(Invocation Invocation, EventKind Kind)>> _events = [];
  private IrBasicBlock? _current;

  public IrLoopTripCollector(IrFunction function, IrProfile profile) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(profile);
    this._function = function;
    this._profile = profile;
    this._current = function.Entry;
    // Implicit control transfers cannot be observed reliably through the CFG alone.
    if (function.HasErrorHandler || function.HasInlineAsm)
      return;
    foreach (var loop in IrLoopAnalysis.Build(function, IrDominators.Build(function)).Loops)
      this.Register(loop);
  }

  internal static IrBasicBlock? NormalExit(IrLoopAnalysis.Loop loop)
    => loop.EnteringBlocks.Count == 0 || loop.Latches.Count == 0
       || loop.ExitingBlocks.Count != 1 || !ReferenceEquals(loop.ExitingBlocks[0], loop.Header)
       || loop.Header.Terminator is not IrCondBr branch
       || loop.Contains(branch.IfTrue) == loop.Contains(branch.IfFalse)
      ? null
      : loop.Contains(branch.IfTrue) ? branch.IfFalse : branch.IfTrue;

  private void Register(IrLoopAnalysis.Loop loop) {
    if (NormalExit(loop) is not { } exit)
      return;
    var invocation = new Invocation(loop.Header);
    this._invocations.Add(invocation);
    foreach (var entering in loop.EnteringBlocks)
      this.AddEvent(entering, loop.Header, invocation, EventKind.Enter);
    foreach (var latch in loop.Latches)
      this.AddEvent(latch, loop.Header, invocation, EventKind.Latch);
    this.AddEvent(loop.Header, exit, invocation, EventKind.Exit);
  }

  private void AddEvent(IrBasicBlock source, IrBasicBlock target, Invocation invocation, EventKind kind) {
    if (!this._events.TryGetValue((source, target), out var events))
      this._events[(source, target)] = events = [];
    events.Add((invocation, kind));
  }

  /// <summary>
  /// Observes one actual edge. The trace must be contiguous and belong to this function.
  /// A normal header exit records the completed invocation, including a zero-trip invocation.
  /// </summary>
  public void ObserveEdge(IrBasicBlock source, IrBasicBlock target) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    if (!ReferenceEquals(source.Parent, this._function) || !ReferenceEquals(source, this._current))
      throw new ArgumentException("trace source must be the current block in this activation", nameof(source));
    if (!ReferenceEquals(target.Parent, this._function) || !source.Successors.Contains(target))
      throw new ArgumentException("trace target must be a successor in this function", nameof(target));
    this._current = target;
    if (!this._events.TryGetValue((source, target), out var events))
      return;
    foreach (var (invocation, kind) in events)
      switch (kind) {
        case EventKind.Enter:
          invocation.Trips = 0;
          break;
        case EventKind.Latch:
          if (invocation.Trips is { } trips)
            invocation.Trips = trips == long.MaxValue ? null : trips + 1;
          break;
        case EventKind.Exit:
          if (invocation.Trips is { } completed)
            this._profile.RecordLoopTrips(invocation.Header, completed);
          invocation.Trips = null;
          break;
      }
  }

  /// <summary>Discards unfinished invocations and starts another activation at the function entry.</summary>
  public void Reset() {
    foreach (var invocation in this._invocations)
      invocation.Trips = null;
    this._current = this._function.Entry;
  }
}
