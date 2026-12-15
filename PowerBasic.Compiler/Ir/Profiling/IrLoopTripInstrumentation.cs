using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Profiling;

/// <summary>
/// Target-independent training probes for normal exits from pre-tested natural loops.
/// Each activation owns its own SSA counter, including recursive and nested activations.
/// The caller supplies a sink accepting (function ordinal, original header id, completed trips),
/// and owns the mapping from function ordinal to name and the native output transport.
/// </summary>
public static class IrLoopTripInstrumentation {

  /// <summary>
  /// Inserts probes before target lowering. The sink must preserve program-visible state.
  /// Use the widest signed integer counter supported by the training target; invocations
  /// exceeding its maximum are discarded rather than wrapped into misleading observations.
  /// Instrument each original function once, before optimization or other CFG instrumentation.
  /// </summary>
  public static int Insert(IrFunction function, IrFunction observer, int functionOrdinal, IrType counterType) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(observer);
    ArgumentNullException.ThrowIfNull(counterType);
    ArgumentOutOfRangeException.ThrowIfNegative(functionOrdinal);
    var maximum = counterType == IrType.I16 ? short.MaxValue
      : counterType == IrType.I32 ? int.MaxValue
      : counterType == IrType.I64 ? long.MaxValue
      : throw new ArgumentException("expected signed i16, i32 or i64 count type", nameof(counterType));
    if (ReferenceEquals(function, observer) || observer.ReturnType != IrType.Void
        || !observer.Parameters.Select(parameter => parameter.Type).SequenceEqual([IrType.I32, IrType.I32, counterType])
        || function.Module is not null && !ReferenceEquals(function.Module, observer.Module))
      throw new ArgumentException("expected a separate void sink (i32 function, i32 header, count)", nameof(observer));

    if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm
        || function.AddressTakenBlocks().Count != 0)
      return 0;

    var loops = IrLoopAnalysis.Build(function, IrDominators.Build(function)).Loops;
    var sites = new List<(IrLoopAnalysis.Loop Loop, IrBasicBlock Exit, IrPhi Count, int Id)>();
    // Install all phis against the original CFG first. Splitting one loop's exit can also
    // change the entering edge or latch of another loop; the second phase repairs all phis.
    foreach (var loop in loops) {
      if (loop.Header.ProfileId is not { } id || IrLoopTripCollector.NormalExit(loop) is not { } exit)
        continue;
      var count = loop.Header.AppendPhi(new IrPhi(counterType));
      foreach (var entering in loop.EnteringBlocks)
        count.AddIncoming(new IrConstantInt(counterType, 0), entering);
      foreach (var latch in loop.Latches) {
        var jump = latch.Terminator!;
        var nonnegative = latch.InsertBefore(new IrCmp(IrCmpPred.Sge, count, new IrConstantInt(counterType, 0)), jump);
        var room = latch.InsertBefore(new IrCmp(IrCmpPred.Slt, count, new IrConstantInt(counterType, maximum)), jump);
        var valid = latch.InsertBefore(new IrBinary(IrBinaryOp.And, nonnegative, room), jump);
        // Select before adding so even the overflow path never performs a signed-overflowing add.
        var incrementBase = latch.InsertBefore(new IrSelect(valid, count, new IrConstantInt(counterType, -2)), jump);
        var next = latch.InsertBefore(new IrBinary(IrBinaryOp.Add, incrementBase, new IrConstantInt(counterType, 1)), jump);
        count.AddIncoming(next, latch);
      }
      sites.Add((loop, exit, count, id));
    }

    foreach (var (loop, exit, count, id) in sites) {
      var header = loop.Header;
      var branch = (IrCondBr)header.Terminator!;
      var stem = $".profile.trip.{id}";
      for (var suffix = 1; function.Blocks.Any(block => block.Label.StartsWith(stem + ".", StringComparison.Ordinal)); ++suffix)
        stem = $".profile.trip.{id}.{suffix}";
      var guard = function.CreateBlock(stem + ".guard");
      var record = function.CreateBlock(stem + ".record");
      if (ReferenceEquals(branch.IfTrue, exit))
        branch.IfTrue = guard;
      else
        branch.IfFalse = guard;

      var valid = guard.Append(new IrCmp(IrCmpPred.Sge, count, new IrConstantInt(counterType, 0)));
      guard.Append(new IrCondBr(valid, record, exit));
      record.Append(new IrCall(IrType.Void, observer,
        [new IrConstantInt(IrType.I32, functionOrdinal), new IrConstantInt(IrType.I32, id), count],
        observer.Convention));
      record.Append(new IrBr(exit));

      foreach (var phi in exit.Phis.ToList()) {
        var value = phi.IncomingFrom(header)!;
        phi.RenameIncomingBlock(header, guard);
        phi.AddIncoming(value, record);
      }
    }
    return sites.Count;
  }
}
