using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0314 — extracts independent adjacent calls into joined hosted task batches.
/// The original call graph is analyzed before any mutation; unknown effects are barriers.
/// </summary>
public static class TaskGraphExtraction {

  private readonly record struct Access(IrValue Pointer, IrType Type, bool Writes);

  /// <summary>Extracts independent call batches; returns the number of dispatched batches.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);

    var summaries = FunctionSummaries.Compute(module);
    var precise = new Dictionary<IrFunction, List<Access>?>(ReferenceEqualityComparer.Instance);
    var batches = new List<IrCall[]>();
    foreach (var function in module.Functions) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var block in function.Blocks)
        _FindBatches(module, block, summaries, precise, batches);
    }

    if (batches.Count == 0)
      return 0;

    var dispatch = ParallelLoopVersioning.GetOrCreateParallelFor(module);
    var ordinal = 0;
    foreach (var batch in batches)
      _Apply(module, dispatch, batch, ref ordinal);
    return batches.Count;
  }

  private static void _FindBatches(IrModule module, IrBasicBlock block, FunctionSummaries summaries,
      Dictionary<IrFunction, List<Access>?> precise, List<IrCall[]> batches) {
    var calls = new List<IrCall>();
    var accesses = new List<Access>();
    foreach (var instruction in block.Instructions) {
      if (instruction is not IrCall call || !_IsTaskCall(call, out var callee)
          || !summaries.For(callee).WritesMemory
          || _Summarize(module, callee, precise, 0) is not { } effects) {
        _FinishBatch();
        continue;
      }

      // A dependence edge to any previous node closes the batch. The join at the
      // end of that batch preserves the edge without a runtime dependency table.
      if (effects.Any(next => accesses.Any(previous => _Conflicts(previous, next))))
        _FinishBatch();
      calls.Add(call);
      accesses.AddRange(effects);
    }
    _FinishBatch();

    void _FinishBatch() {
      if (calls.Count >= 2)
        batches.Add(calls.ToArray());
      calls.Clear();
      accesses.Clear();
    }
  }

  private static bool _Conflicts(Access first, Access second)
    => (first.Writes || second.Writes)
      && IrAliasAnalysis.MayAlias(first.Pointer, first.Type, second.Pointer, second.Type);

  private static bool _IsTaskCall(IrCall call, out IrFunction callee) {
    callee = (call.Callee as IrFunction)!;
    return callee is not null && call.Type.IsVoid && call.ArgCount == 0
      && callee.ReturnType.IsVoid && callee.Parameters.Count == 0 && !callee.IsVarArgs;
  }

  private static List<Access>? _Summarize(IrModule module, IrFunction function,
      Dictionary<IrFunction, List<Access>?> cache, int depth) {
    if (cache.TryGetValue(function, out var cached))
      return cached;
    // A provisional unknown also rejects recursive call graphs. Bound the depth
    // of the proof so adversarially deep call chains cannot exhaust the stack.
    if (depth >= 64)
      return null;
    cache[function] = null;
    if (!ReferenceEquals(function.Module, module) || function.Blocks.Count != 1
        || function.HasErrorHandler || function.HasInlineAsm || function.IsVarArgs
        || !function.ReturnType.IsVoid || function.Parameters.Count != 0
        || function.Name.Equals("main", StringComparison.OrdinalIgnoreCase)
        || function.Blocks[0].Terminator is not IrRet { HasValue: false })
      return null;

    var accesses = new List<Access>();
    foreach (var instruction in function.AllInstructions) {
      switch (instruction) {
        case IrLoad { IsDeviceRead: false } load when _IsOrdinaryAccess(module, load.Pointer, load.Type):
          accesses.Add(new(load.Pointer, load.Type, false));
          break;
        case IrStore { IsPackedMode13Write: false } store
            when _IsOrdinaryAccess(module, store.Pointer, store.Value.Type):
          accesses.Add(new(store.Pointer, store.Value.Type, true));
          break;
        case IrCall call when _IsTaskCall(call, out var callee)
            && _Summarize(module, callee, cache, depth + 1) is { } nested:
          accesses.AddRange(nested);
          break;
        case IrRet { HasValue: false }:
          break;
        default:
          if (!_IsSafeOperation(module, instruction))
            return null;
          break;
      }
    }
    return cache[function] = accesses;
  }

  private static bool _IsSafeOperation(IrModule module, IrInstruction instruction) => instruction switch {
    IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
      or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } binary => _IsInteger(binary.Type),
    IrCmp cmp => _IsInteger(cmp.Lhs.Type) && _IsInteger(cmp.Rhs.Type),
    IrCast { Op: IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt } cast
      => _IsInteger(cast.Value.Type) && _IsInteger(cast.Type),
    IrGep { BasePtr: IrGlobalVariable global } gep => _IsOrdinaryAccess(module, gep, global.ValueType),
    _ => false,
  };

  private static bool _IsInteger(IrType type) => type.IsInteger && type.Bits is 1 or 8 or 16 or 32 or 64;

  private static bool _IsOrdinaryAccess(IrModule module, IrValue pointer, IrType type) {
    if (!_IsInteger(type) || type.Bits == 1 || IrAliasAnalysis.StorageBytes(type) is not { } bytes)
      return false;
    var root = pointer;
    long offset = 0;
    if (pointer is IrGep gep) {
      if (gep.ByteOffset is not IrConstantInt index || !_IsInteger(index.Type) || index.Value < 0
          || (index.Type.Bits < 64 && index.Value >= (1L << (index.Type.Bits - 1))))
        return false;
      if (gep.ElementType is not null && !Equals(gep.ElementType, type))
        return false;
      if (gep.ElementType is not null && index.Value > long.MaxValue / bytes)
        return false;
      offset = gep.ElementType is null ? index.Value : index.Value * bytes;
      root = gep.BasePtr;
    }

    // Only aligned whole elements in real module-owned integer storage are admitted.
    return root is IrGlobalVariable global && module.Globals.Contains(global)
      && !global.HasConstantInitializer && Equals(global.ValueType, type)
      && offset % bytes == 0 && offset / bytes < global.Count;
  }

  private static void _Apply(IrModule module, IrFunction dispatch, IrCall[] batch, ref int ordinal) {
    string name;
    do
      name = $"pb_parallel_tasks_{ordinal++}";
    while (module.FindFunction(name) is not null || module.FindGlobal(name) is not null);

    var index = new IrArgument(IrType.I64, 0, "task");
    var helper = module.AddFunction(new IrFunction(name, IrType.Void, [index]) { NoInline = true });
    var next = helper.CreateBlock("entry");
    for (var i = 0; i < batch.Length; ++i) {
      var original = batch[i];
      var body = next;
      if (i != batch.Length - 1) {
        body = helper.CreateBlock($"task.{i}");
        var test = next.Append(new IrCmp(IrCmpPred.Eq, index, new IrConstantInt(IrType.I64, i)));
        var fallback = helper.CreateBlock($"next.{i}");
        next.Append(new IrCondBr(test, body, fallback));
        next = fallback;
      }
      body.Append(new IrCall(IrType.Void, original.Callee, [], original.Convention));
      body.Append(new IrRet());
    }

    batch[0].Parent!.InsertBefore(new IrCall(IrType.Void, dispatch, [
      new IrConstantInt(IrType.I64, 0), new IrConstantInt(IrType.I64, 1),
      new IrConstantInt(IrType.I64, batch.Length), helper,
    ]), batch[0]);
    foreach (var call in batch)
      call.EraseFromParent();
  }
}
