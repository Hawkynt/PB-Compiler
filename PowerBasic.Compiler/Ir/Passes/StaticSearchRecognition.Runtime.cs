namespace PowerBasic.Compiler.Ir.Passes;

public static partial class StaticSearchRecognition {

  /// <summary>
  /// O0073 — a first-match search of a word array whose contents are not a compile-time table. The
  /// loop must visit every element from index zero in order and yield only the index; O0335 payloads
  /// and preserved hit regions stay proven for constant tables only.
  /// </summary>
  private static bool TryRuntimeScan(IrFunction function, CountedLoop loop, IrConstantInt start, IrConstantInt step,
      IrCmp comparison, SearchResult result, out Search search, out IrInstruction[] operands) {
    search = null!;
    operands = [];
    if (!start.IsZero || step.Value != 1 || result.Payload is not null || result.PreservedHit is not null
        || !loop.Counter.Type.Equals(IrType.I16) || !result.Type.Equals(IrType.I16)
        || loop.Trips is < 1 or > short.MaxValue)
      return false;
    var (candidateLoad, key) = comparison.Lhs is IrLoad
      ? (comparison.Lhs, comparison.Rhs) : (comparison.Rhs, comparison.Lhs);
    if (candidateLoad is not IrLoad { IsDeviceRead: false, Pointer: IrGep gep } load)
      return false;
    IrType element;
    int count;
    switch (gep.BasePtr) {
      case IrGlobalVariable { Bytes: null, FloatingValues: null, ExtendedValues: null } global:
        (element, count) = (global.ValueType, global.Count);
        break;
      case IrAlloca alloca when ReferenceEquals(alloca.Parent, function.Entry):
        (element, count) = (alloca.Allocated, alloca.Count);
        break;
      default:
        return false;
    }
    if (element is not { IsInteger: true, Bits: 16 } || count != loop.Trips
        || gep.ElementType is { } typed && !typed.SameStorage(element)
        || !load.Type.SameStorage(element) || !key.Type.SameStorage(element)
        || !TryIndexExpression(gep.ByteOffset, loop.Counter, gep.ElementType is null ? 2 : 1,
          Enumerable.Range(0, count).ToArray(), out var indexOps))
      return false;

    search = new(key, null, [], [], element.IsUnsigned, result, Runtime: new(gep.BasePtr, element, count));
    operands = [.. indexOps, gep, load];
    return true;
  }

  /// <summary>
  /// The existing numeric ARRAY SCAN ABI returns a one-based hit or zero. Translate the hit
  /// to the loop's original index and leave the original failure path intact.
  /// </summary>
  private static void RewriteRuntimeScan(IrModule module, IrFunction function, CountedLoop loop, Search search) {
    var scan = search.Runtime!;
    var failure = Failure(function, search.Result);
    var preheader = loop.Preheader;
    preheader.Terminator!.EraseFromParent();
    var builder = new IrBuilder(preheader);
    var hitPosition = EmitScan(module, builder, scan, search.Key);
    var hit = function.CreateBlock($"array.scan.hit.{function.Blocks.Count}");
    var found = builder.Cmp(IrCmpPred.Ne, hitPosition, Word(0));
    builder.CondBr(found, hit, failure);
    EmitHit(hit, search.Result, hit.Append(new IrBinary(IrBinaryOp.Sub, hitPosition, Word(1))));

    if (search.Result.Phi is { } resultPhi)
      foreach (var block in loop.Region)
        resultPhi.RemoveIncoming(block);
    foreach (var block in loop.Region.ToList())
      function.RemoveBlock(block);
  }

  private static IrValue EmitScan(IrModule module, IrBuilder builder, RuntimeScan scan, IrValue key) {
    NumericArrayIdiomRuntime.EmitHeader(module, builder, scan.Storage, scan.Element, scan.Count);
    NumericArrayIdiomRuntime.Store(module, builder, "rt_num_relop", new IrConstantInt(IrType.I8, 0), IrType.I8);
    // The F80 cell is raw staging storage. An unsigned word is read by the DOS runtime
    // using a signed dword FILD; explicitly clear the upper word left by earlier scans.
    var match = scan.Element.IsUnsigned ? builder.Cast(IrCastOp.ZExt, key, IrType.I32) : key;
    NumericArrayIdiomRuntime.Store(module, builder, "rt_num_match", match, IrType.F80);
    return builder.Call(IrType.I16, NumericArrayIdiomRuntime.Declare(module, "rt_array_scan_num", IrType.I16));
  }

  private static IrConstantInt Word(int value) => new(IrType.I16, value);
}
