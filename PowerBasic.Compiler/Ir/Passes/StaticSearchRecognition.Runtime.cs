namespace PowerBasic.Compiler.Ir.Passes;

public static partial class StaticSearchRecognition {

  private static bool CanUseRuntimeScan(CountedLoop loop, SearchShape shape)
    => loop.Counter.Type.Equals(IrType.I16) && shape.Result.Type.Equals(IrType.I16)
       && shape.Element is { IsInteger: true, Bits: 16 }
       && loop.Trips is >= 1 and <= short.MaxValue
       && (shape.Storage is IrAlloca || shape.Storage is IrGlobalVariable { Bytes: null, FloatingValues: null });

  /// <summary>
  /// The existing numeric ARRAY SCAN ABI returns a one-based hit or zero. Translate the hit
  /// to the loop's original index and leave the original failure path intact.
  /// </summary>
  private static void RewriteRuntimeScan(IrModule module, IrFunction function, CountedLoop loop, SearchShape shape) {
    var failure = Failure(function, shape.Result);
    var preheader = loop.Preheader;
    preheader.Terminator!.EraseFromParent();
    var builder = new IrBuilder(preheader);
    var hitPosition = EmitScan(module, builder, shape, (int)loop.Trips);
    var hit = function.CreateBlock($"array.scan.hit.{function.Blocks.Count}");
    var found = builder.Cmp(IrCmpPred.Ne, hitPosition, Word(0));
    builder.CondBr(found, hit, failure);

    var index = hit.Append(new IrBinary(IrBinaryOp.Sub, hitPosition, Word(1)));
    if (shape.Result.Phi is { } resultPhi) {
      hit.Append(new IrBr(shape.Result.Exit));
      resultPhi.AddIncoming(index, hit);
      foreach (var block in loop.Region)
        resultPhi.RemoveIncoming(block);
    } else
      hit.Append(new IrRet(index));
    foreach (var block in loop.Region.ToList())
      function.RemoveBlock(block);
  }

  private static IrValue EmitScan(IrModule module, IrBuilder builder, SearchShape shape, int count) {
    NumericArrayIdiomRuntime.EmitHeader(module, builder, shape.Storage, shape.Element, count);
    NumericArrayIdiomRuntime.Store(module, builder, "rt_num_relop", new IrConstantInt(IrType.I8, 0), IrType.I8);
    // The F80 cell is raw staging storage. An unsigned word is read by the DOS runtime
    // using a signed dword FILD; explicitly clear the upper word left by earlier scans.
    var match = shape.Element.IsUnsigned ? builder.Cast(IrCastOp.ZExt, shape.Key, IrType.I32) : shape.Key;
    NumericArrayIdiomRuntime.Store(module, builder, "rt_num_match", match, IrType.F80);
    return builder.Call(IrType.I16, NumericArrayIdiomRuntime.Declare(module, "rt_array_scan_num", IrType.I16));
  }

  private static IrConstantInt Word(int value) => new(IrType.I16, value);
}
