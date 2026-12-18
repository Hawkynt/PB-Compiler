namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0037 — exact binary-grid FOR recurrences with signed word counters.</summary>
public static class FixedPointForCounters {

  /// <summary>Replaces bounded fractional IEEE counters; returns the number transformed.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm || IrDominators.Build(fn) is not { } dominators)
      return 0;

    var count = 0;
    foreach (var header in fn.Blocks)
      foreach (var phi in header.Phis.ToArray())
        if (phi.Parent is not null && (phi.Type == IrType.F32 || phi.Type == IrType.F64)
            && TryRewrite(phi, dominators))
          ++count;
    return count;
  }

  private static bool TryRewrite(IrPhi phi, IrDominators dominators) {
    var header = phi.Parent!;
    if (phi.IncomingBlocks.Count != 2 || header.Terminator is not IrCondBr {
        Condition: IrCmp guard } branch || !ReferenceEquals(guard.Lhs, phi)
        || guard.Pred is not (IrCmpPred.Fole or IrCmpPred.Foge)
        || Constant(guard.Rhs) is not { } limit)
      return false;

    IrBasicBlock? entry = null, latch = null;
    IrBinary? increment = null;
    foreach (var predecessor in phi.IncomingBlocks) {
      if (phi.IncomingFrom(predecessor) is IrBinary { Op: IrBinaryOp.FAdd or IrBinaryOp.FSub } add
          && ReferenceEquals(add.Lhs, phi) && ReferenceEquals(add.Parent, predecessor)) {
        latch = predecessor;
        increment = add;
      } else
        entry = predecessor;
    }

    if (entry is null || latch is null || increment is null || increment.Users.Count != 1
        || !ReferenceEquals(increment.Users[0], phi)
        || phi.IncomingFrom(entry) is not { } initial || Constant(initial) is not { } start
        || Constant(increment.Rhs) is not { } step
        || dominators.Dominates(header, entry)
        || !dominators.EdgeDominates(header, branch.IfTrue, latch))
      return false;

    if (increment.Op == IrBinaryOp.FSub)
      step = -step;
    if (step == 0 || (step > 0) != (guard.Pred == IrCmpPred.Fole)
        || !TryGrid(start, limit, step, out var grid))
      return false;

    Rewrite(phi, guard, increment, entry, latch, grid);
    return true;
  }

  private static double? Constant(IrValue value) {
    if (value is IrConstantFloat c && c.TryGetDoubleExact(out var number))
      return double.IsFinite(number) && BitConverter.DoubleToInt64Bits(number) != long.MinValue ? number : null;
    // Integer bounds are often widened by lowering before the constant folder reaches them.
    if (value is IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP, Value: IrConstantInt i } cast
        && i.Type.Bits is > 0 and <= 32) {
      var bits = i.ZeroExtended;
      var shift = 64 - i.Type.Bits;
      var signed = unchecked((long)(bits << shift)) >> shift;
      return cast.Op == IrCastOp.SIToFP ? signed : (double)bits;
    }
    return null;
  }

  private readonly record struct Grid(long Start, long Limit, long Step, int FractionBits);

  private static bool TryGrid(double start, double limit, double step, out Grid grid) {
    grid = default;
    for (var k = 0; k <= 16; ++k) {
      var scale = 1 << k;
      var a = start * scale;
      var b = limit * scale;
      var d = step * scale;
      if (!FitsWord(a) || !FitsWord(b) || !FitsWord(d))
        continue;

      // Integral recurrences belong to O0012. A fractional recurrence needs a nonzero scale.
      if (k == 0)
        return false;

      var first = (long)a;
      var last = (long)b;
      var stride = (long)d;
      var enters = stride > 0 ? first <= last : first >= last;
      var failing = enters ? first + ((last - first) / stride + 1) * stride : first;
      if (!FitsWord(failing))
        return false;

      grid = new(first, last, stride, k);
      return true;
    }
    return false;
  }

  private static bool FitsWord(double value)
    => value is >= short.MinValue and <= short.MaxValue && value == Math.Truncate(value);

  private static void Rewrite(IrPhi phi, IrCmp guard, IrBinary increment, IrBasicBlock entry,
      IrBasicBlock latch, Grid grid) {
    var header = phi.Parent!;
    var counter = header.AppendPhi(new IrPhi(IrType.I16) { Name = phi.Name });
    var next = latch.InsertBefore(new IrBinary(IrBinaryOp.Add, counter,
      new IrConstantInt(IrType.I16, grid.Step)), increment);
    counter.AddIncoming(new IrConstantInt(IrType.I16, grid.Start), entry);
    counter.AddIncoming(next, latch);
    var test = header.InsertBefore(new IrCmp(
      grid.Step > 0 ? IrCmpPred.Sle : IrCmpPred.Sge, counter,
      new IrConstantInt(IrType.I16, grid.Limit)) { IsSourceCondition = guard.IsSourceCondition }, guard);
    guard.ReplaceAllUsesWith(test);
    guard.EraseFromParent();

    var materialized = new Dictionary<IrBasicBlock, IrValue>();
    foreach (var user in phi.Users.ToArray()) {
      if (ReferenceEquals(user, increment))
        continue;
      // A phi reads on an incoming edge, so materialize at the original definition for such uses.
      var block = user is IrPhi ? header : user.Parent!;
      if (!materialized.TryGetValue(block, out var value)) {
        var anchor = block.Instructions.First(i => i is not IrPhi);
        var widened = block.InsertBefore(new IrCast(IrCastOp.SIToFP, counter, phi.Type), anchor);
        value = block.InsertBefore(new IrBinary(IrBinaryOp.FMul, widened,
          new IrConstantFloat(phi.Type, 1.0 / (1 << grid.FractionBits))), anchor);
        materialized.Add(block, value);
      }
      user.ReplaceOperand(phi, value);
    }

    phi.EraseFromParent();
    increment.EraseFromParent();
  }
}
