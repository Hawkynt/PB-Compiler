using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0125 — schedule independent diagonals of a dependence-proven rectangular nest.</summary>
public static class LoopSkewing {

  // Bound compile-time work independently of the size of the inner iteration space.
  private const int _MAX_OUTER_TRIPS = 4096;
  private const int _MAX_ACCESSES = 16;
  private const long _MAX_DEPENDENCE_WORK = 8_000_000;

  /// <summary>Skews canonical nests and returns the number changed.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changed = 0;
    foreach (var header in fn.Blocks.ToArray())
      if (LoopInterchange.TryMatch(fn, header, allowConstantDivision: true) is { } nest
          && TrySchedule(nest, out var factor)) {
        Apply(nest, factor);
        ++changed;
      }
    return changed;
  }

  private static bool TrySchedule(LoopInterchange.Nest nest, out long factor) {
    factor = 1;
    var outer = nest.Outer;
    var inner = nest.Inner;
    var body = nest.InnerBranch.IfTrue;
    // The shared matcher also admits deeper, enclosed, imperfect and multi-block nests and
    // closed reductions; skewing keeps to one perfect two-level nest with a single body block.
    if (nest.Trips.Length != 2 || nest.SwapAxis != 0
        || inner.Preheader.Instructions.Count != 1
        || outer.Header.Phis.Count() != 1 + nest.InnerExitCarriers.Count
        || inner.Region.Count > 3
        || inner.Region.Any(block => block != inner.Header && block != body && block != inner.Latch)
        || (body != inner.Latch && (body.Terminator is not IrBr toLatch || toLatch.Target != inner.Latch)))
      return false;
    if (outer.Header.IsSourceEmptyLoopHeader || inner.Header.IsSourceEmptyLoopHeader
        || outer.Trips is < 2 or > _MAX_OUTER_TRIPS || inner.Trips < 2
        || !ValueRange.OfType(outer.Counter.Type).Contains(nest.OuterCounter.Step * (outer.Trips - 1))
        || !ValueRange.OfType(inner.Counter.Type).Contains(nest.InnerCounter.Step * (inner.Trips - 1))
        || !Equals(outer.Counter.Type, inner.Counter.Type)
        || inner.Header.Phis.Count() != 1
        || nest.Accesses.Count is 0 or > _MAX_ACCESSES)
      return false;

    // Reject side entrances and unusual uses of the old control values. All reconstructed
    // coordinates will be defined in the single body block, not in the loop headers.
    if (outer.Region.Any(block => block != outer.Header
        && block.Predecessors.Any(pred => !outer.Region.Contains(pred)))
        || !CounterUsesAreSupported(outer, nest.OuterNext, nest.OuterBranch, nest, body)
        || !CounterUsesAreSupported(inner, nest.InnerNext, nest.InnerBranch, nest, body))
      return false;

    foreach (var access in nest.Accesses)
      if (!IsOwnedInBounds(access.Address, outer.Trips, inner.Trips)
          || access.Instruction is IrLoad { IsDeviceRead: true }
          || access.Instruction is IrStore { IsPackedMode13Write: true })
        return false;

    var hasInnerDependence = false;
    var budget = _MAX_DEPENDENCE_WORK;
    foreach (var first in nest.Accesses)
      foreach (var second in nest.Accesses) {
        if ((!first.Writes && !second.Writes) || first.Address.Root != second.Address.Root)
          continue;
        if (!CheckDistances(first.Address, second.Address, outer.Trips, inner.Trips, ref hasInnerDependence, ref factor, ref budget))
          return false;
      }
    return hasInnerDependence && factor <= inner.Trips
      && ValueRange.OfType(outer.Counter.Type).Contains(factor * (outer.Trips - 1) + inner.Trips);
  }

  private static bool CounterUsesAreSupported(CountedLoop loop, IrBinary next, IrCondBr branch,
      LoopInterchange.Nest nest, IrBasicBlock body)
    => loop.Test.Users.All(user => ReferenceEquals(user, branch))
      && next.Users.All(user => ReferenceEquals(user, loop.Counter))
      && loop.Counter.Users.All(user => ReferenceEquals(user, loop.Test)
        || ReferenceEquals(user, next)
        || nest.InnerExitCarriers.Any(carrier => ReferenceEquals(carrier, user))
        || ReferenceEquals(user.Parent, body)
        || (user.Parent is { } parent && !nest.Outer.Region.Contains(parent)));

  private static bool IsOwnedInBounds(LoopInterchange.NestedAddress address, long rows, long columns) {
    var (elementType, count) = address.Root switch {
      IrAlloca slot => (slot.Allocated, slot.Count),
      IrGlobalVariable global when global.Bytes is null => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    if (IrAliasAnalysis.StorageBytes(elementType) is not { } size || count <= 0 || address.Bytes > 16)
      return false;
    var outer = (Int128)address.Strides[0] * (rows - 1);
    var inner = (Int128)address.Strides[1] * (columns - 1);
    var lo = (Int128)address.Constant + Int128.Min(0, outer) + Int128.Min(0, inner);
    var hi = (Int128)address.Constant + Int128.Max(0, outer) + Int128.Max(0, inner) + address.Bytes;
    return lo >= 0 && hi <= (Int128)size * count;
  }

  // Every cross-iteration conflict is a flow, anti, or output dependence in original
  // lexicographic order. For equal coefficients, the overlap equation depends only on
  // (dx,dy), not on the source point. Enumerate dx and the possible byte overlaps,
  // then solve exactly for dy. Every bounded distance has a witness in the rectangle.
  private static bool CheckDistances(LoopInterchange.NestedAddress first, LoopInterchange.NestedAddress second,
      long rows, long columns, ref bool hasInnerDependence, ref long factor, ref long budget) {
    if (first.Strides[0] != second.Strides[0] || first.Strides[1] != second.Strides[1]
        || first.Strides[1] == 0)
      return CheckGeneralDistances(first, second, rows, columns, ref hasInnerDependence, ref factor, ref budget);
    budget -= rows * (first.Bytes + second.Bytes - 1);
    if (budget < 0)
      return false;
    for (long dx = 0; dx < rows; ++dx)
      for (var overlap = 1 - first.Bytes; overlap < second.Bytes; ++overlap) {
        var numerator = (Int128)first.Constant - second.Constant - (Int128)first.Strides[0] * dx - overlap;
        if (numerator % first.Strides[1] != 0)
          continue;
        var dy = numerator / first.Strides[1];
        if (dy <= -columns || dy >= columns || (dx == 0 && dy <= 0))
          continue;
        RecordDistance(dx, (long)dy, ref hasInnerDependence, ref factor);
      }
    return true;
  }

  // General MIV fallback: enumerate the first three coordinates and solve the fourth
  // exactly, including partial byte overlap. Declining on work exhaustion is not a proof.
  private static bool CheckGeneralDistances(LoopInterchange.NestedAddress first, LoopInterchange.NestedAddress second,
      long rows, long columns, ref bool hasInnerDependence, ref long factor, ref long budget) {
    var work = (Int128)rows * (rows + 1) / 2 * columns * (first.Bytes + second.Bytes - 1);
    if (work > budget)
      return false;
    budget -= (long)work;

    for (long x1 = 0; x1 < rows; ++x1)
      for (var x2 = x1; x2 < rows; ++x2)
        for (long y1 = 0; y1 < columns; ++y1) {
          var delta = (Int128)first.Constant + (Int128)first.Strides[0] * x1
            + (Int128)first.Strides[1] * y1 - second.Constant - (Int128)second.Strides[0] * x2;
          for (var overlap = 1 - first.Bytes; overlap < second.Bytes; ++overlap) {
            var numerator = delta - overlap;
            if (second.Strides[1] == 0) {
              if (numerator != 0)
                continue;
              // All sink columns conflict; the earliest gives the strongest factor constraint.
              if (x2 != x1)
                RecordDistance(x2 - x1, -y1, ref hasInnerDependence, ref factor);
              else if (y1 + 1 < columns)
                hasInnerDependence = true;
              continue;
            }

            if (numerator % second.Strides[1] != 0)
              continue;
            var y2 = numerator / second.Strides[1];
            if (y2 < 0 || y2 >= columns || (x1 == x2 && y2 <= y1))
              continue;
            RecordDistance(x2 - x1, (long)y2 - y1, ref hasInnerDependence, ref factor);
          }
        }
    return true;
  }

  private static void RecordDistance(long dx, long dy, ref bool hasInnerDependence, ref long factor) {
    if (dx == 0)
      hasInnerDependence = true;
    else if (dy <= 0)
      factor = Math.Max(factor, -dy / dx + 1);
  }

  private static void Apply(LoopInterchange.Nest nest, long factor) {
    var outer = nest.Outer;
    var inner = nest.Inner;
    var type = outer.Counter.Type;
    var wave = outer.Header.AppendPhi(new IrPhi(type) { Name = "skew.wave" });
    var x = inner.Header.AppendPhi(new IrPhi(type) { Name = "skew.x" });
    var zero = new IrConstantInt(type, 0);
    var one = new IrConstantInt(type, 1);
    var lastX = new IrConstantInt(type, outer.Trips - 1);
    var lastY = new IrConstantInt(type, inner.Trips - 1);
    var end = new IrConstantInt(type, factor * (outer.Trips - 1) + inner.Trips);
    var scale = new IrConstantInt(type, factor);

    var waveTest = outer.Header.InsertBefore(new IrCmp(IrCmpPred.Slt, wave, end), outer.Test);
    nest.OuterBranch.SetOperand(0, waveTest);

    // Clip each diagonal to the original rectangle, without executing empty points.
    var pre = inner.Preheader;
    var preEnd = pre.Terminator!;
    var lower = pre.InsertBefore(new IrBinary(IrBinaryOp.Sub, wave, lastY), preEnd);
    var below = pre.InsertBefore(new IrCmp(IrCmpPred.Slt, lower, zero), preEnd);
    IrValue startX = pre.InsertBefore(new IrSelect(below, zero, lower), preEnd);
    IrValue upper = wave;
    if (factor != 1) {
      // The clamp makes the division nonnegative; adding f-1 rounds the lower bound up.
      var rounded = pre.InsertBefore(new IrBinary(IrBinaryOp.Add, startX,
        new IrConstantInt(type, factor - 1)), preEnd);
      startX = pre.InsertBefore(new IrBinary(IrBinaryOp.SDiv, rounded, scale), preEnd);
      upper = pre.InsertBefore(new IrBinary(IrBinaryOp.SDiv, wave, scale), preEnd);
    }
    var above = pre.InsertBefore(new IrCmp(IrCmpPred.Sgt, upper, lastX), preEnd);
    var endX = pre.InsertBefore(new IrSelect(above, lastX, upper), preEnd);

    var xTest = inner.Header.InsertBefore(new IrCmp(IrCmpPred.Sle, x, endX), inner.Test);
    nest.InnerBranch.SetOperand(0, xTest);
    var nextWave = outer.Latch.InsertBefore(new IrBinary(IrBinaryOp.Add, wave, one), nest.OuterNext);
    var nextX = inner.Latch.InsertBefore(new IrBinary(IrBinaryOp.Add, x, one), nest.InnerNext);
    wave.AddIncoming(zero, outer.Preheader);
    wave.AddIncoming(nextWave, outer.Latch);
    x.AddIncoming(startX, pre);
    x.AddIncoming(nextX, inner.Latch);

    var body = nest.InnerBranch.IfTrue;
    var anchor = body.Instructions[0];
    IrValue scaledX = factor == 1 ? x : body.InsertBefore(new IrBinary(IrBinaryOp.Mul, x, scale), anchor);
    var y = body.InsertBefore(new IrBinary(IrBinaryOp.Sub, wave, scaledX), anchor);
    var originalI = Reconstruct(body, anchor, x, nest.OuterCounter);
    var originalJ = Reconstruct(body, anchor, y, nest.InnerCounter);

    foreach (var carrier in nest.InnerExitCarriers) {
      carrier.ReplaceAllUsesWith(nest.InnerCounter.Final);
      carrier.EraseFromParent();
    }
    ReplaceCounter(outer, nest.OuterNext, originalI, nest.OuterCounter.Final, body);
    ReplaceCounter(inner, nest.InnerNext, originalJ, nest.InnerCounter.Final, body);
  }

  private static IrValue Reconstruct(IrBasicBlock body, IrInstruction anchor, IrValue index,
      LoopInterchange.CounterInfo counter) {
    if (counter.Step != 1)
      index = body.InsertBefore(new IrBinary(IrBinaryOp.Mul, index, counter.StepConstant), anchor);
    return body.InsertBefore(new IrBinary(IrBinaryOp.Add, index, counter.Start), anchor);
  }

  private static void ReplaceCounter(CountedLoop loop, IrBinary next, IrValue coordinate,
      IrConstantInt final, IrBasicBlock body) {
    foreach (var user in loop.Counter.Users.ToArray()) {
      if (ReferenceEquals(user, loop.Test) || ReferenceEquals(user, next))
        continue;
      user.ReplaceOperand(loop.Counter, ReferenceEquals(user.Parent, body) ? coordinate : final);
    }
    loop.Test.EraseFromParent();
    loop.Counter.EraseFromParent();
    next.EraseFromParent();
  }
}
