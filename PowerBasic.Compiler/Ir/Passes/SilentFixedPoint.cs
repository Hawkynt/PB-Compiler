using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0075: retain exact dyadic numerators in LONG until a floating observation.</summary>
public static class SilentFixedPoint {
  private const int _MAX_SCALE = 31;

  // Value = numerator * 2^-Scale. Bounds refer to the numerator, not the float.
  private readonly record struct Fact(int Scale, long Lo, long Hi) {
    public bool Fits(IrType type) {
      var limit = type.Bits == 32 ? 1L << 24 : int.MaxValue;
      return type.IsIeeeFloat && type.Bits is 32 or 64 or 80 && this.Lo <= this.Hi
        && this.Scale is >= 0 and <= _MAX_SCALE
        && this.Lo >= (type.Bits == 32 ? -limit : int.MinValue) && this.Hi <= limit;
    }

    public Fact Align(int scale) => new(scale, this.Lo << (scale - this.Scale), this.Hi << (scale - this.Scale));
    public bool ContainsZero => this.Lo <= 0 && this.Hi >= 0;
  }

  private sealed record Plan(IrValue Source, Fact Fact, Plan? Left = null, Plan? Right = null, int Ops = 0,
    bool Fractional = false);

  public static int Run(IrFunction fn) => RunCore(fn, null);

  public static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));

    var changes = RunCore(fn, cast => analyses.Get(IrAnalyses.Ranges)?.RangeAt(cast.Value, cast.Parent!)
      ?? ValueRange.OfType(cast.Value.Type));
    return changes == 0 ? IrPassResult.Unchanged : IrPassResult.ChangedPreservingSets(changes, IrAnalysisSets.Cfg);
  }

  private static int RunCore(IrFunction fn, Func<IrCast, ValueRange>? range) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    // Query range facts before any mutation; the loop matcher needs no cached value facts.
    var changes = RecoverChains(fn, range);
    foreach (var block in fn.Blocks)
      changes += RecoverAccumulators(fn, block);
    return changes;
  }

  private static int RecoverChains(IrFunction fn, Func<IrCast, ValueRange>? range) {
    var inference = new Inference(range);
    var roots = fn.AllInstructions.OfType<IrBinary>()
      .Where(binary => binary.IsFloatOp && !binary.HasNoUsers)
      .Select(binary => inference.Infer(binary, 0))
      .OfType<Plan>().Where(plan => plan is { Ops: >= 2, Fractional: true }).ToArray();
    if (roots.Length == 0)
      return 0;

    // Select the entire proved dependency component, including shared values. A value used outside
    // the component retains its original floating representation at that boundary.
    var selected = new HashSet<IrValue>();
    var pending = new Stack<Plan>(roots);
    while (pending.TryPop(out var pendingPlan)) {
      if (!selected.Add(pendingPlan.Source))
        continue;
      if (pendingPlan.Left is { } left)
        pending.Push(left);
      if (pendingPlan.Right is { } right)
        pending.Push(right);
    }

    var numerators = new Dictionary<IrValue, IrValue>();
    foreach (var plan in inference.Order.Where(plan => selected.Contains(plan.Source))) {
      var numerator = Emit(plan, numerators);
      numerators.Add(plan.Source, numerator);
      if (plan.Source is not IrInstruction instruction
          || plan.Source is IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP })
        continue; // a shared integer-to-float leaf can keep its existing conversion
      var external = instruction.Users.Where(user => !selected.Contains(user)).Distinct().ToArray();
      if (external.Length == 0)
        continue;
      var observation = Observe(numerator, plan.Fact.Scale, instruction.Type, instruction);
      foreach (var user in external)
        user.ReplaceOperand(instruction, observation);
    }

    foreach (var plan in inference.Order.AsEnumerable().Reverse())
      if (selected.Contains(plan.Source) && plan.Source is IrInstruction { HasNoUsers: true } instruction)
        instruction.EraseFromParent();
    return roots.Length;
  }

  private static Fact? Constant(IrValue value) {
    if (value is not IrConstantFloat c || !c.TryGetDoubleExact(out var number)
        || !double.IsFinite(number) || (number == 0 && BitConverter.DoubleToInt64Bits(number) < 0))
      return null;
    for (var scale = 0; scale <= _MAX_SCALE; ++scale) {
      var numerator = Math.ScaleB(number, scale);
      if (numerator is < int.MinValue or > int.MaxValue)
        return null;
      if (numerator == Math.Truncate(numerator)) {
        var fact = new Fact(scale, (long)numerator, (long)numerator);
        return fact.Fits(value.Type) ? fact : null;
      }
    }
    return null;
  }

  private sealed class Inference(Func<IrCast, ValueRange>? range) {
    private readonly Dictionary<IrValue, Plan?> _plans = [];
    public List<Plan> Order { get; } = [];

    public Plan? Infer(IrValue value, int depth) {
      if (depth > 32 || !value.Type.IsIeeeFloat)
        return null;
      if (this._plans.TryGetValue(value, out var previous))
        return previous;
      // The dependency graph is normally acyclic (phis are not expression nodes).
      this._plans[value] = null;
      var plan = this.InferCore(value, depth);
      this._plans[value] = plan;
      if (plan is not null)
        this.Order.Add(plan);
      return plan;
    }

    private Plan? InferCore(IrValue value, int depth) {
      if (Constant(value) is { } literal)
        return new(value, literal, Fractional: literal.Scale != 0);

      if (value is IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP } widen) {
        var type = widen.Value.Type;
        var signed = widen.Op == IrCastOp.SIToFP;
        if (!type.IsInteger || type.Bits is < 2 or > 32 || signed != type.Signed)
          return null;
        var bounds = ValueRange.OfType(type);
        if (widen.Value is IrConstantInt constant)
          bounds = ValueRange.Of(signed ? CountedLoop.Truncate(type, constant.Value) : (long)constant.ZeroExtended);
        else if (range is not null)
          bounds = bounds.Meet(range(widen));
        var fact = new Fact(0, bounds.Lo, bounds.Hi);
        return fact.Fits(value.Type) ? new(value, fact) : null;
      }

      if (value is IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } precision
          && this.Infer(precision.Value, depth + 1) is { } operand && operand.Fact.Fits(value.Type))
        return new(value, operand.Fact, operand, Ops: operand.Ops, Fractional: operand.Fractional);

      if (value is not IrBinary { IsFloatOp: true } binary
          || this.Infer(binary.Lhs, depth + 1) is not { } left
          || this.Infer(binary.Rhs, depth + 1) is not { } right
          || Combine(binary, left.Fact, right.Fact) is not { } result)
        return null;
      return new(value, result, left, right, Math.Min(2, left.Ops + right.Ops + 1),
        left.Fractional || right.Fractional || result.Scale != 0);
    }
  }

  private static Fact? Combine(IrBinary binary, Fact left, Fact right) {
    Fact result;
    switch (binary.Op) {
      case IrBinaryOp.FAdd:
      case IrBinaryOp.FSub: {
        var scale = Math.Max(left.Scale, right.Scale);
        left = left.Align(scale);
        right = right.Align(scale);
        if (!left.Fits(binary.Type) || !right.Fits(binary.Type))
          return null;
        result = binary.Op == IrBinaryOp.FAdd ? new(scale, left.Lo + right.Lo, left.Hi + right.Hi)
          : new(scale, left.Lo - right.Hi, left.Hi - right.Lo);
        break;
      }
      case IrBinaryOp.FMul: {
        // Integer zero cannot encode an IEEE negative zero.
        if ((left.ContainsZero && right.Lo < 0) || (right.ContainsZero && left.Lo < 0))
          return null;
        long[] products = [left.Lo * right.Lo, left.Lo * right.Hi, left.Hi * right.Lo, left.Hi * right.Hi];
        result = new(left.Scale + right.Scale, products.Min(), products.Max());
        break;
      }
      case IrBinaryOp.FDiv:
        if (binary.Rhs is not IrConstantFloat || right.Scale != 0 || right.Lo != right.Hi
            || right.Lo <= 0 || (right.Lo & (right.Lo - 1)) != 0)
          return null;
        result = left with { Scale = left.Scale + System.Numerics.BitOperations.Log2((ulong)right.Lo) };
        break;
      default:
        return null;
    }
    return result.Fits(binary.Type) ? result : null;
  }

  private static IrConstantInt Integer(long value) => new(IrType.I32, value);

  private static IrValue Emit(Plan plan, Dictionary<IrValue, IrValue> numerators) {
    if (plan.Source is IrConstantFloat)
      return Integer(plan.Fact.Lo);
    var at = (IrInstruction)plan.Source;
    var block = at.Parent!;
    if (at is IrCast cast) {
      if (plan.Left is { } operand)
        return numerators[operand.Source];
      if (cast.Value.Type == IrType.I32)
        return cast.Value;
      var extension = cast.Value.Type.Bits == 32 ? IrCastOp.BitCast
        : cast.Op == IrCastOp.SIToFP ? IrCastOp.SExt : IrCastOp.ZExt;
      return block.InsertBefore(new IrCast(extension, cast.Value, IrType.I32), at);
    }

    var binary = (IrBinary)at;
    var left = numerators[plan.Left!.Source];
    if (binary.Op == IrBinaryOp.FDiv)
      return left; // dividing by a power of two only moves the binary point
    var right = numerators[plan.Right!.Source];
    if (binary.Op is IrBinaryOp.FAdd or IrBinaryOp.FSub) {
      left = Align(left, plan.Fact.Scale - plan.Left!.Fact.Scale, at);
      right = Align(right, plan.Fact.Scale - plan.Right!.Fact.Scale, at);
    }
    if (binary.Op == IrBinaryOp.FMul) {
      if (left is IrConstantInt { Value: 1 })
        return right;
      if (right is IrConstantInt { Value: 1 })
        return left;
    }
    var op = binary.Op switch {
      IrBinaryOp.FAdd => IrBinaryOp.Add,
      IrBinaryOp.FSub => IrBinaryOp.Sub,
      _ => IrBinaryOp.Mul,
    };
    return block.InsertBefore(new IrBinary(op, left, right), at);
  }

  private static IrValue Align(IrValue value, int shift, IrInstruction at) {
    if (shift == 0)
      return value;
    if (value is IrConstantInt constant)
      return Integer(constant.Value << shift);
    return at.Parent!.InsertBefore(new IrBinary(IrBinaryOp.Shl, value, Integer(shift)), at);
  }

  private static IrValue Observe(IrValue numerator, int scale, IrType type, IrInstruction at) {
    var block = at.Parent!;
    IrValue widened = block.InsertBefore(new IrCast(IrCastOp.SIToFP, numerator, type), at);
    return scale == 0 ? widened : block.InsertBefore(
      new IrBinary(IrBinaryOp.FMul, widened, new IrConstantFloat(type, Math.ScaleB(1, -scale))), at);
  }

  private static int RecoverAccumulators(IrFunction fn, IrBasicBlock header) {
    if (!header.Phis.Any(p => p.Type.IsIeeeFloat) || CountedLoop.Match(fn, header) is not { } loop
        || loop.Region.Count != 2 || !loop.Counter.Type.Signed || loop.Counter.Type.Bits is not (16 or 32)
        || header.Terminator is not IrCondBr branch || branch.IfTrue != loop.Latch
        || loop.Latch.Terminator is not IrBr || loop.Latch.Predecessors.Count() != 1)
      return 0;

    var changes = 0;
    foreach (var phi in header.Phis.ToArray())
      if (RecoverAccumulator(phi, loop))
        ++changes;
    return changes;
  }

  private static bool RecoverAccumulator(IrPhi phi, CountedLoop loop) {
    if (!phi.Type.IsIeeeFloat || phi.IncomingBlocks.Count != 2
        || phi.IncomingFrom(loop.Preheader) is not { } initial || Constant(initial) is not { } start
        || phi.IncomingFrom(loop.Latch) is not IrBinary { Op: IrBinaryOp.FAdd or IrBinaryOp.FSub } step
        || step.Parent != loop.Latch || step.Lhs != phi || Constant(step.Rhs) is not { } stride
        || step.Users.Any(user => user != phi && (user is IrPhi || user.Parent is null))
        || phi.Users.Any(user => user is IrPhi || user.Parent is null))
      return false;

    var scale = Math.Max(start.Scale, stride.Scale);
    if (scale == 0)
      return false;
    start = start.Align(scale);
    stride = stride.Align(scale);
    if (!start.Fits(phi.Type) || !stride.Fits(phi.Type))
      return false;
    var delta = step.Op == IrBinaryOp.FAdd ? stride.Lo : -stride.Lo;
    if (delta is < int.MinValue or > int.MaxValue)
      return false;
    var end = start.Lo + delta * loop.Trips;
    if (!new Fact(scale, Math.Min(start.Lo, end), Math.Max(start.Lo, end)).Fits(phi.Type))
      return false;

    var counter = loop.Header.AppendPhi(new IrPhi(IrType.I32) { Name = phi.Name });
    var next = loop.Latch.InsertBefore(new IrBinary(IrBinaryOp.Add, counter, Integer(delta)), step);
    counter.AddIncoming(Integer(start.Lo), loop.Preheader);
    counter.AddIncoming(next, loop.Latch);
    foreach (var user in phi.Users.Distinct().ToArray()) {
      if (user == step)
        continue;
      user.ReplaceOperand(phi, Observe(counter, scale, phi.Type, user));
    }
    foreach (var user in step.Users.Distinct().ToArray()) {
      if (user == phi)
        continue;
      user.ReplaceOperand(step, Observe(next, scale, step.Type, user));
    }
    // Break the recurrence before erasing either instruction.
    phi.ReplaceAllUsesWith(counter);
    step.ReplaceAllUsesWith(next);
    step.EraseFromParent();
    phi.EraseFromParent();
    return true;
  }
}
