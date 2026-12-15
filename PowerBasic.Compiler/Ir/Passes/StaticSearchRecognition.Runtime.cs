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
    var descriptor = builder.Call(IrType.I16,
      DeclareRuntime(module, "rt_arr_desc", IrType.I16, IrType.Ptr, IrType.I16, IrType.I16, IrType.I16),
      shape.Storage, Word(0), Word(2), Word(count));
    StoreRuntime(module, builder, "rt_arpb", descriptor, IrType.I16);
    StoreRuntime(module, builder, "rt_arpb_start", Word(0), IrType.I16);
    StoreRuntime(module, builder, "rt_arpb_count", Word(count), IrType.I16);
    StoreRuntime(module, builder, "rt_num_tagdesc", Word(0), IrType.I16);
    StoreRuntime(module, builder, "rt_num_kind", Byte(0), IrType.I8);
    StoreRuntime(module, builder, "rt_num_size", Byte(2), IrType.I8);
    StoreRuntime(module, builder, "rt_num_load", Byte(shape.Element.IsUnsigned ? 4 : 2), IrType.I8);
    StoreRuntime(module, builder, "rt_num_relop", Byte(0), IrType.I8);
    StoreRuntime(module, builder, "rt_num_match", shape.Key, IrType.F80);
    return builder.Call(IrType.I16, DeclareRuntime(module, "rt_array_scan_num", IrType.I16));
  }

  private static IrConstantInt Word(int value) => new(IrType.I16, value);
  private static IrConstantInt Byte(int value) => new(IrType.I8, value);

  private static IrFunction DeclareRuntime(IrModule module, string name, IrType result, params IrType[] parameters)
    => module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, result,
      parameters.Select((type, index) => new IrArgument(type, index))));

  private static void StoreRuntime(IrModule module, IrBuilder builder, string name, IrValue value, IrType cellType)
    => builder.Store(value, module.FindGlobal(name) ?? module.AddGlobal(new IrGlobalVariable(name, cellType)));
}
