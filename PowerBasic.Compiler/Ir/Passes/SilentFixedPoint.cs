namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0075: retain exact dyadic numerators in LONG until a floating observation.</summary>
public static class SilentFixedPoint {
  private const int _MAX_SCALE = 24;

  // Value = numerator * 2^-Scale. Bounds refer to the numerator, not the float.
  private readonly record struct Fact(int Scale, long Lo, long Hi) {
    public bool Fits(IrType type) {
      var limit = type.Bits == 32 ? 1L << 24 : int.MaxValue;
      return type.IsIeeeFloat && this.Scale is >= 0 and <= _MAX_SCALE
        && this.Lo >= (type.Bits == 32 ? -limit : int.MinValue) && this.Hi <= limit;
    }

    public Fact Align(int scale) => new(scale, this.Lo << (scale - this.Scale), this.Hi << (scale - this.Scale));
    public bool ContainsZero => this.Lo <= 0 && this.Hi >= 0;
  }

  private sealed record Plan(IrValue Source, Fact Fact, Plan? Left = null, Plan? Right = null, int Ops = 0,
    bool Fractional = false);

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changes = 0;
    foreach (var block in fn.Blocks) {
      changes += RecoverAccumulators(fn, block);
      foreach (var root in block.Instructions.OfType<IrBinary>().Reverse().ToArray()) {
        if (root.Parent is null || root.HasNoUsers || !root.IsFloatOp)
          continue;
        if (Infer(root, root, 0) is not { Ops: >= 2, Fractional: true } plan)
          continue;
        var numerator = Emit(plan, root);
        root.ReplaceAllUsesWith(Observe(numerator, plan.Fact.Scale, root.Type, root));
        EraseTree(plan);
        ++changes;
      }
    }
    return changes;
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

  private static Plan? Infer(IrValue value, IrBinary root, int depth) {
    if (depth > 32 || !value.Type.IsIeeeFloat)
      return null;
    if (Constant(value) is { } literal)
      return new(value, literal, Fractional: literal.Scale != 0);

    if (value is IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP } widen) {
      var bits = widen.Value.Type.Bits;
      if (!widen.Value.Type.IsInteger || bits is < 2 or > 16)
        return null;
      var signed = widen.Op == IrCastOp.SIToFP;
      var fact = signed ? new Fact(0, -(1L << (bits - 1)), (1L << (bits - 1)) - 1)
        : new Fact(0, 0, (1L << bits) - 1);
      return fact.Fits(value.Type) ? new(value, fact) : null;
    }

    // Only consume single-use arithmetic within the root's block; never duplicate a shared computation.
    if (value is not IrInstruction instruction || instruction.Parent != root.Parent
        || (!ReferenceEquals(value, root) && value.Users.Count != 1))
      return null;
    if (value is IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } precision
        && Infer(precision.Value, root, depth + 1) is { } operand && operand.Fact.Fits(value.Type))
      return new(value, operand.Fact, operand, Ops: operand.Ops, Fractional: operand.Fractional);

    if (value is not IrBinary { IsFloatOp: true } binary
        || Infer(binary.Lhs, root, depth + 1) is not { } left
        || Infer(binary.Rhs, root, depth + 1) is not { } right
        || Combine(binary, left.Fact, right.Fact) is not { } result)
      return null;
    return new(value, result, left, right, left.Ops + right.Ops + 1,
      left.Fractional || right.Fractional || result.Scale != 0);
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

  private static IrValue Emit(Plan plan, IrInstruction at) {
    var block = at.Parent!;
    if (plan.Source is IrConstantFloat)
      return Integer(plan.Fact.Lo);
    if (plan.Source is IrCast cast) {
      if (plan.Left is { } operand)
        return Emit(operand, at);
      return block.InsertBefore(new IrCast(cast.Op == IrCastOp.SIToFP ? IrCastOp.SExt : IrCastOp.ZExt,
        cast.Value, IrType.I32), at);
    }

    var binary = (IrBinary)plan.Source;
    var left = Emit(plan.Left!, at);
    if (binary.Op == IrBinaryOp.FDiv)
      return left; // dividing by a power of two only moves the binary point
    var right = Emit(plan.Right!, at);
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

  private static void EraseTree(Plan plan) {
    if (plan.Source is not IrInstruction { Parent: not null, HasNoUsers: true } instruction)
      return;
    instruction.EraseFromParent();
    if (plan.Left is { } left)
      EraseTree(left);
    if (plan.Right is { } right)
      EraseTree(right);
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
        || step.Users.Count != 1 || step.Users[0] != phi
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
    // Break the recurrence before erasing either instruction.
    phi.ReplaceAllUsesWith(counter);
    step.EraseFromParent();
    phi.EraseFromParent();
    return true;
  }
}
