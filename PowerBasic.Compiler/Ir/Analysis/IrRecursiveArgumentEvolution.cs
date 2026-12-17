using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>O0168 — modular recurrence shapes and inductive ranges on direct self-call edges.</summary>
public sealed class IrRecursiveArgumentEvolution {

  /// <summary>A parameter carried unchanged (null step), by integer add/subtract, or by a byte GEP.</summary>
  public sealed record Recurrence(IrArgument Parameter, IrValue? Step, bool IsSubtraction, bool IsPointer);

  /// <summary>A bound on consecutive self-call edges, not on all work done by the procedure.</summary>
  public sealed record DepthBound(IrArgument Parameter, long Delta, long Limit, ValueRange EntryRange) {
    /// <summary>Maximum recursive edges over all possible entries known to the analysis.</summary>
    public long MaximumEdges => this.MaxEdges(this.Delta < 0 ? this.EntryRange.Hi : this.EntryRange.Lo);

    /// <summary>Maximum activation depth, including the initial activation.</summary>
    public long MaximumActivations => this.MaximumEdges + 1;

    /// <summary>Maximum recursive edges starting at a representable entry value.</summary>
    public long MaxEdges(long start) {
      if (!ValueRange.OfType(this.Parameter.Type).Contains(start))
        throw new ArgumentOutOfRangeException(nameof(start));
      return this.Delta < 0
        ? start < this.Limit ? 0 : (start - this.Limit) / -this.Delta + 1
        : start > this.Limit ? 0 : (this.Limit - start) / this.Delta + 1;
    }
  }

  private readonly Dictionary<IrArgument, Recurrence> _recurrences = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrArgument, ValueRange> _ranges = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrFunction, DepthBound> _depths = new(ReferenceEqualityComparer.Instance);

  private IrRecursiveArgumentEvolution() { }

  internal static IrRecursiveArgumentEvolution Build(IrModule module, IrCallGraph graph) {
    var result = new IrRecursiveArgumentEvolution();
    var farTargets = GlobalDce.FarEntryTargets(module);
    foreach (var function in module.Functions)
      result.Analyze(function, graph, graph.IsFullyVisible(function) && !farTargets.Contains(function));
    return result;
  }

  public Recurrence? RecurrenceFor(IrArgument parameter) {
    ArgumentNullException.ThrowIfNull(parameter);
    return this._recurrences.GetValueOrDefault(parameter);
  }

  public DepthBound? DepthFor(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    return this._depths.GetValueOrDefault(function);
  }

  public ValueRange RangeFor(IrArgument parameter) {
    ArgumentNullException.ThrowIfNull(parameter);
    return this._ranges.GetValueOrDefault(parameter, ValueRange.OfType(parameter.Type));
  }

  private void Analyze(IrFunction function, IrCallGraph graph, bool visible) {
    if (function.IsDeclaration || function.HasInlineAsm || function.HasErrorHandler)
      return;
    var calls = graph.DirectCallsFrom(function)
      .Where(call => ReferenceEquals(call.Callee, function)).ToArray();
    if (calls.Length == 0 || calls.Any(call => call.ArgCount != function.Parameters.Count))
      return;

    var dom = IrDominators.Build(function)!;
    // Include all syntactic edges in the agreement test; an unreachable edge costs precision only.
    var entries = graph.DirectCallsTo(function)
      .Where(call => !ReferenceEquals(call.Parent?.Parent, function)).ToArray();
    var initial = new Dictionary<IrArgument, ValueRange>(ReferenceEqualityComparer.Instance);
    foreach (var parameter in function.Parameters) {
      var index = parameter.Index;
      var recurrence = Match(parameter, calls[0].Operands[index + 1], function);
      if (recurrence is null || calls.Skip(1).Any(call =>
          !Agrees(recurrence, Match(parameter, call.Operands[index + 1], function))))
        continue;
      this._recurrences.Add(parameter, recurrence);
      var seed = InitialRange(parameter, entries, visible);
      initial.Add(parameter, seed);
      if (recurrence.Step is null) {
        this._ranges.Add(parameter, seed);
        continue;
      }
      if (TryBound(recurrence, calls, dom, seed, out var bound)) {
        this._ranges.Add(parameter, EvolvedRange(seed, bound));
        if (!this._depths.ContainsKey(function)
            || bound.MaximumEdges < this._depths[function].MaximumEdges)
          this._depths[function] = bound;
      }
    }

    if (!this._depths.TryGetValue(function, out var depth))
      return;
    var edges = depth.MaximumEdges;
    foreach (var (parameter, seed) in initial) {
      if (this._ranges.ContainsKey(parameter) || !Supported(parameter.Type))
        continue;
      var recurrence = this._recurrences[parameter];
      var step = recurrence.Step switch {
        IrConstantInt c when Supported(c.Type) => ValueRange.Of(Number(c)),
        IrArgument argument => this.RangeFor(argument),
        _ => ValueRange.Top,
      };
      if (recurrence.IsSubtraction)
        step = step.Negate();
      var movement = step.Multiply(new ValueRange(0, edges));
      this._ranges.Add(parameter, seed.Add(movement).Fit(parameter.Type));
    }
  }

  private static Recurrence? Match(IrArgument parameter, IrValue value, IrFunction function) {
    if (!Equals(value.Type, parameter.Type))
      return null;
    if (ReferenceEquals(value, parameter))
      return new(parameter, null, false, parameter.Type.IsPointer);
    if (parameter.Type.IsPointer && value is IrGep { ElementType: null } gep
        && ReferenceEquals(gep.BasePtr, parameter) && IsStep(gep.ByteOffset, function))
      return new(parameter, gep.ByteOffset, false, true);
    if (!IsScalarInteger(parameter.Type) || value is not IrBinary binary)
      return null;
    if (binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub && ReferenceEquals(binary.Lhs, parameter)
        && Equals(binary.Rhs.Type, parameter.Type) && IsStep(binary.Rhs, function))
      return new(parameter, binary.Rhs, binary.Op == IrBinaryOp.Sub, false);
    if (binary.Op == IrBinaryOp.Add && ReferenceEquals(binary.Rhs, parameter)
        && Equals(binary.Lhs.Type, parameter.Type) && IsStep(binary.Lhs, function))
      return new(parameter, binary.Lhs, false, false);
    return null;
  }

  private static bool IsStep(IrValue value, IrFunction function)
    => IsScalarInteger(value.Type) && (value is IrConstantInt
      || value is IrArgument argument && function.Parameters.Any(p => ReferenceEquals(p, argument)));

  private static bool Agrees(Recurrence first, Recurrence? other)
    => other is not null && first.IsPointer == other.IsPointer && first.IsSubtraction == other.IsSubtraction
      && (ReferenceEquals(first.Step, other.Step)
        || first.Step is IrConstantInt a && other.Step is IrConstantInt b
          && Equals(a.Type, b.Type) && a.ZeroExtended == b.ZeroExtended);

  private static bool IsScalarInteger(IrType type) => type.IsInteger && type.Bits is > 1 and <= 64;

  private static bool Supported(IrType type) => type.IsInteger && type.Bits is > 1 and <= 32;

  private static long Number(IrConstantInt constant) {
    var bits = constant.Type.Bits;
    var value = (long)constant.ZeroExtended;
    return constant.Type.Signed && value >= (1L << (bits - 1)) ? value - (1L << bits) : value;
  }

  private static ValueRange InitialRange(IrArgument parameter, IrCall[] entries, bool visible) {
    var whole = ValueRange.OfType(parameter.Type);
    if (!Supported(parameter.Type) || !visible || entries.Length == 0)
      return whole;
    var range = ValueRange.Bottom;
    foreach (var call in entries) {
      if (parameter.Index >= call.ArgCount || call.Operands[parameter.Index + 1] is not IrConstantInt c
          || !Equals(c.Type, parameter.Type))
        return whole;
      range = range.Join(ValueRange.Of(Number(c)));
    }
    return range;
  }

  private static bool TryBound(Recurrence recurrence, IrCall[] calls, IrDominators dom,
      ValueRange seed, out DepthBound bound) {
    bound = null!;
    var parameter = recurrence.Parameter;
    if (recurrence.IsPointer || !Supported(parameter.Type) || recurrence.Step is not IrConstantInt step)
      return false;
    var delta = Number(step) * (recurrence.IsSubtraction ? -1 : 1);
    if (delta == 0)
      return false;
    var whole = ValueRange.OfType(parameter.Type);
    var guards = ValueRange.Bottom;
    foreach (var call in calls) {
      if (call.Parent is not { } block || !dom.IsReachable(block))
        return false;
      var guard = GuardRange(parameter, block, dom);
      if (guard.IsEmpty)
        return false;
      var next = guard.Add(ValueRange.Of(delta));
      if (next.Lo < whole.Lo || next.Hi > whole.Hi)
        return false; // a modular update is not a mathematical decrease/increase at the wrap boundary
      guards = guards.Join(guard);
    }
    bound = new(parameter, delta, delta < 0 ? guards.Lo : guards.Hi, seed);
    return true;
  }

  private static ValueRange GuardRange(IrArgument parameter, IrBasicBlock block, IrDominators dom) {
    var range = ValueRange.OfType(parameter.Type);
    foreach (var from in dom.ReversePostorder) {
      if (from.Terminator is not IrCondBr { Condition: IrCmp cmp } branch)
        continue;
      var onTrue = dom.EdgeDominates(from, branch.IfTrue, block);
      var onFalse = dom.EdgeDominates(from, branch.IfFalse, block);
      if (onTrue == onFalse)
        continue;
      var pred = cmp.Pred;
      IrConstantInt constant;
      if (ReferenceEquals(cmp.Lhs, parameter) && cmp.Rhs is IrConstantInt right)
        constant = right;
      else if (ReferenceEquals(cmp.Rhs, parameter) && cmp.Lhs is IrConstantInt left) {
        constant = left;
        pred = Swap(pred);
      } else
        continue;
      if (!Equals(constant.Type, parameter.Type))
        continue;
      if (!onTrue)
        pred = Negate(pred);
      var limit = Number(constant);
      var signed = parameter.Type.Signed;
      ValueRange constraint = pred switch {
        IrCmpPred.Eq => ValueRange.Of(limit),
        IrCmpPred.Ne when limit == range.Lo => new(limit + 1, long.MaxValue),
        IrCmpPred.Ne when limit == range.Hi => new(long.MinValue, limit - 1),
        IrCmpPred.Sgt when signed => new(limit + 1, long.MaxValue),
        IrCmpPred.Sge when signed => new(limit, long.MaxValue),
        IrCmpPred.Slt when signed => new(long.MinValue, limit - 1),
        IrCmpPred.Sle when signed => new(long.MinValue, limit),
        IrCmpPred.Ugt when !signed => new(limit + 1, long.MaxValue),
        IrCmpPred.Uge when !signed => new(limit, long.MaxValue),
        IrCmpPred.Ult when !signed => new(long.MinValue, limit - 1),
        IrCmpPred.Ule when !signed => new(long.MinValue, limit),
        _ => ValueRange.Top,
      };
      range = range.Meet(constraint);
    }
    return range;
  }

  private static IrCmpPred Swap(IrCmpPred pred) => pred switch {
    IrCmpPred.Sgt => IrCmpPred.Slt, IrCmpPred.Sge => IrCmpPred.Sle,
    IrCmpPred.Slt => IrCmpPred.Sgt, IrCmpPred.Sle => IrCmpPred.Sge,
    IrCmpPred.Ugt => IrCmpPred.Ult, IrCmpPred.Uge => IrCmpPred.Ule,
    IrCmpPred.Ult => IrCmpPred.Ugt, IrCmpPred.Ule => IrCmpPred.Uge,
    _ => pred,
  };

  private static IrCmpPred Negate(IrCmpPred pred) => pred switch {
    IrCmpPred.Eq => IrCmpPred.Ne, IrCmpPred.Ne => IrCmpPred.Eq,
    IrCmpPred.Sgt => IrCmpPred.Sle, IrCmpPred.Sge => IrCmpPred.Slt,
    IrCmpPred.Slt => IrCmpPred.Sge, IrCmpPred.Sle => IrCmpPred.Sgt,
    IrCmpPred.Ugt => IrCmpPred.Ule, IrCmpPred.Uge => IrCmpPred.Ult,
    IrCmpPred.Ult => IrCmpPred.Uge, IrCmpPred.Ule => IrCmpPred.Ugt,
    _ => pred,
  };

  private static ValueRange EvolvedRange(ValueRange seed, DepthBound bound) {
    if (bound.MaximumEdges == 0)
      return seed;
    return bound.Delta < 0
      ? new(Math.Min(seed.Lo, bound.Limit + bound.Delta), seed.Hi)
      : new(seed.Lo, Math.Max(seed.Hi, bound.Limit + bound.Delta));
  }
}
