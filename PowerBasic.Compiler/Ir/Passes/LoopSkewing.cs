using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0125 — schedule independent diagonals of a dependence-proven rectangular nest.</summary>
public static class LoopSkewing {

  // Bound compile-time work independently of the size of the inner iteration space.
  private const int _MAX_OUTER_TRIPS = 4096;
  private const int _MAX_ACCESSES = 16;

  /// <summary>Skews canonical nests and returns the number changed.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changed = 0;
    foreach (var header in fn.Blocks.ToArray())
      if (LoopInterchange.TryMatch(fn, header) is { } nest && CanSchedule(nest)) {
        Apply(nest);
        ++changed;
      }
    return changed;
  }

  private static bool CanSchedule(LoopInterchange.Nest nest) {
    var outer = nest.Outer;
    var inner = nest.Inner;
    var body = nest.InnerBranch.IfTrue;
    if (outer.Header.IsSourceEmptyLoopHeader || inner.Header.IsSourceEmptyLoopHeader
        || outer.Trips is < 2 or > _MAX_OUTER_TRIPS || inner.Trips < 2
        || nest.OuterCounter.Step != 1 || nest.InnerCounter.Step != 1
        || !Equals(outer.Counter.Type, inner.Counter.Type)
        || inner.Header.Phis.Count() != 1
        || !ValueRange.OfType(outer.Counter.Type).Contains(outer.Trips + inner.Trips - 1)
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
    foreach (var first in nest.Accesses)
      foreach (var second in nest.Accesses) {
        if ((!first.Writes && !second.Writes) || first.Address.Root != second.Address.Root)
          continue;
        if (!CheckDistances(first.Address, second.Address, outer.Trips, inner.Trips, ref hasInnerDependence))
          return false;
      }
    return hasInnerDependence;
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

  private static bool IsOwnedInBounds(LoopInterchange.Address2 address, long rows, long columns) {
    var (elementType, count) = address.Root switch {
      IrAlloca slot => (slot.Allocated, slot.Count),
      IrGlobalVariable global when global.Bytes is null => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    if (IrAliasAnalysis.StorageBytes(elementType) is not { } size || count <= 0 || address.Bytes > 16)
      return false;
    var outer = (Int128)address.OuterStride * (rows - 1);
    var inner = (Int128)address.InnerStride * (columns - 1);
    var lo = (Int128)address.Constant + Int128.Min(0, outer) + Int128.Min(0, inner);
    var hi = (Int128)address.Constant + Int128.Max(0, outer) + Int128.Max(0, inner) + address.Bytes;
    return lo >= 0 && hi <= (Int128)size * count;
  }

  // Every cross-iteration conflict is a flow, anti, or output dependence in original
  // lexicographic order. For equal coefficients, the overlap equation depends only on
  // (dx,dy), not on the source point. Enumerate dx and the possible byte overlaps,
  // then solve exactly for dy. Every bounded distance has a witness in the rectangle.
  private static bool CheckDistances(LoopInterchange.Address2 first, LoopInterchange.Address2 second,
      long rows, long columns, ref bool hasInnerDependence) {
    if (first.OuterStride != second.OuterStride || first.InnerStride != second.InnerStride
        || first.InnerStride == 0)
      return false;
    for (long dx = 0; dx < rows; ++dx)
      for (var overlap = 1 - first.Bytes; overlap < second.Bytes; ++overlap) {
        var numerator = (Int128)first.Constant - second.Constant - (Int128)first.OuterStride * dx - overlap;
        if (numerator % first.InnerStride != 0)
          continue;
        var dy = numerator / first.InnerStride;
        if (dy <= -columns || dy >= columns || (dx == 0 && dy <= 0))
          continue;
        if (dx + dy <= 0)
          return false;
        hasInnerDependence |= dx == 0;
      }
    return true;
  }

  private static void Apply(LoopInterchange.Nest nest) {
    var outer = nest.Outer;
    var inner = nest.Inner;
    var type = outer.Counter.Type;
    var wave = outer.Header.AppendPhi(new IrPhi(type) { Name = "skew.wave" });
    var x = inner.Header.AppendPhi(new IrPhi(type) { Name = "skew.x" });
    var zero = new IrConstantInt(type, 0);
    var one = new IrConstantInt(type, 1);
    var lastX = new IrConstantInt(type, outer.Trips - 1);
    var lastY = new IrConstantInt(type, inner.Trips - 1);
    var end = new IrConstantInt(type, outer.Trips + inner.Trips - 1);

    var waveTest = outer.Header.InsertBefore(new IrCmp(IrCmpPred.Slt, wave, end), outer.Test);
    nest.OuterBranch.SetOperand(0, waveTest);

    // Clip each diagonal to the original rectangle, without executing empty points.
    var pre = inner.Preheader;
    var preEnd = pre.Terminator!;
    var lower = pre.InsertBefore(new IrBinary(IrBinaryOp.Sub, wave, lastY), preEnd);
    var below = pre.InsertBefore(new IrCmp(IrCmpPred.Slt, lower, zero), preEnd);
    var startX = pre.InsertBefore(new IrSelect(below, zero, lower), preEnd);
    var above = pre.InsertBefore(new IrCmp(IrCmpPred.Sgt, wave, lastX), preEnd);
    var endX = pre.InsertBefore(new IrSelect(above, lastX, wave), preEnd);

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
    var y = body.InsertBefore(new IrBinary(IrBinaryOp.Sub, wave, x), anchor);
    var originalI = body.InsertBefore(new IrBinary(IrBinaryOp.Add, x, nest.OuterCounter.Start), anchor);
    var originalJ = body.InsertBefore(new IrBinary(IrBinaryOp.Add, y, nest.InnerCounter.Start), anchor);

    foreach (var carrier in nest.InnerExitCarriers) {
      carrier.ReplaceAllUsesWith(nest.InnerCounter.Final);
      carrier.EraseFromParent();
    }
    ReplaceCounter(outer, nest.OuterNext, originalI, nest.OuterCounter.Final, body);
    ReplaceCounter(inner, nest.InnerNext, originalJ, nest.InnerCounter.Final, body);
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
