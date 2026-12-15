using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0314 — extracts independent adjacent calls into joined hosted task batches.
/// The original call graph is analyzed before any mutation; unknown effects are barriers.
/// </summary>
public static class TaskGraphExtraction {

  private const int _MAX_CALL_DEPTH = 64;
  private const int _MAX_PROOF_INSTRUCTIONS = 4096;

  private readonly record struct Address(IrGlobalVariable Root, long Offset);
  private readonly record struct Access(Address Address, IrType Type, bool Writes);

  /// <summary>Extracts independent call batches; returns the number of dispatched batches.</summary>
  public static int Run(IrModule module) => Run(module, out _);

  internal static int Run(IrModule module, out HashSet<IrFunction> loopTasks) {
    ArgumentNullException.ThrowIfNull(module);
    loopTasks = new(ReferenceEqualityComparer.Instance);

    var summaries = FunctionSummaries.Compute(module);
    var batches = new List<IrCall[]>();
    foreach (var function in module.Functions) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var block in function.Blocks)
        _FindBatches(module, block, summaries, batches);
    }

    var ordinal = 0;
    if (batches.Count != 0) {
      var dispatch = ParallelLoopVersioning.GetOrCreateParallelFor(module);
      foreach (var batch in batches)
        ApplyBatch(module, dispatch, batch, ref ordinal);
    }
    return batches.Count + TaskLoopRegions.Run(module, loopTasks, ref ordinal);
  }

  private static void _FindBatches(IrModule module, IrBasicBlock block, FunctionSummaries summaries,
      List<IrCall[]> batches) {
    var calls = new List<IrCall>();
    var accesses = new HashSet<Access>();
    var empty = new Dictionary<IrArgument, Address>();
    foreach (var instruction in block.Instructions) {
      // A constant, in-bounds global address has no observable evaluation and
      // can be reconstructed in the task helper even if it follows another call.
      if (instruction is IrGep gep && _TryPointer(module, gep, empty, out _))
        continue;

      if (instruction is not IrCall call || !_IsTaskCall(call, out var callee)
          || !summaries.For(callee).WritesMemory
          || _Summarize(module, call) is not { } effects) {
        _FinishBatch();
        continue;
      }

      // A dependence edge to any previous node closes the batch. The join at the
      // end of that batch preserves the edge without a runtime dependency table.
      if (effects.Any(next => accesses.Any(previous => _Conflicts(previous, next))))
        _FinishBatch();
      calls.Add(call);
      accesses.UnionWith(effects);
    }
    _FinishBatch();

    void _FinishBatch() {
      if (calls.Count >= 2)
        batches.Add(calls.ToArray());
      calls.Clear();
      accesses.Clear();
    }
  }

  private static bool _Conflicts(Access first, Access second) {
    if (!first.Writes && !second.Writes)
      return false;
    // Both footprints contain only complete, naturally aligned elements of their
    // declared global type. Distinct elements in one object cannot overlap.
    if (ReferenceEquals(first.Address.Root, second.Address.Root))
      return first.Address.Offset == second.Address.Offset;
    return IrAliasAnalysis.MayAlias(first.Address.Root, first.Type, second.Address.Root, second.Type);
  }

  private static bool _IsTaskCall(IrCall call, out IrFunction callee) {
    callee = (call.Callee as IrFunction)!;
    return callee is not null && call.Type.IsVoid && callee.ReturnType.IsVoid && !callee.IsVarArgs
      && call.ArgCount == callee.Parameters.Count;
  }

  private static HashSet<Access>? _Summarize(IrModule module, IrCall call) {
    var result = new HashSet<Access>();
    var active = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
    var budget = _MAX_PROOF_INSTRUCTIONS;
    return _Collect(module, call, new Dictionary<IrArgument, Address>(), active, result, ref budget)
      ? result : null;
  }

  private static bool _Collect(IrModule module, IrCall call, Dictionary<IrArgument, Address> callerBindings,
      HashSet<IrFunction> active, HashSet<Access> accesses, ref int budget) {
    if (!_IsTaskCall(call, out var function) || !ReferenceEquals(function.Module, module)
        || function.Blocks.Count != 1 || function.HasErrorHandler || function.HasInlineAsm
        || function.Name.Equals("main", StringComparison.OrdinalIgnoreCase)
        || function.Blocks[0].Terminator is not IrRet { HasValue: false }
        || active.Count >= _MAX_CALL_DEPTH || !_TryBind(module, call, function, callerBindings, out var bindings)
        || !active.Add(function))
      return false;

    try {
      foreach (var instruction in function.AllInstructions) {
        if (--budget < 0)
          return false;
        switch (instruction) {
          case IrLoad { IsDeviceRead: false } load:
            if (!_TryAccess(module, load.Pointer, load.Type, false, bindings, accesses))
              return false;
            break;
          case IrStore { IsPackedMode13Write: false } store:
            if (!_TryAccess(module, store.Pointer, store.Value.Type, true, bindings, accesses))
              return false;
            break;
          case IrCall nested:
            if (!_Collect(module, nested, bindings, active, accesses, ref budget))
              return false;
            break;
          case IrRet { HasValue: false }:
            break;
          case IrGep gep:
            if (!_TryPointer(module, gep, bindings, out _))
              return false;
            break;
          default:
            if (!IsSafeIntegerOperation(instruction))
              return false;
            break;
        }
      }
      return true;
    } finally {
      active.Remove(function);
    }
  }

  private static bool _TryBind(IrModule module, IrCall call, IrFunction callee,
      Dictionary<IrArgument, Address> callerBindings, out Dictionary<IrArgument, Address> bindings) {
    bindings = new(ReferenceEqualityComparer.Instance);
    var i = 0;
    foreach (var actual in call.Args) {
      var formal = callee.Parameters[i++];
      if (!Equals(formal.Type, actual.Type))
        return false;
      if (Equals(formal.Type, IrType.Ptr)) {
        if (!_TryPointer(module, actual, callerBindings, out var address))
          return false;
        bindings.Add(formal, address);
      } else if (actual is not IrConstantInt || !_IsInteger(formal.Type))
        return false;
    }
    return true;
  }

  private static bool _TryAccess(IrModule module, IrValue pointer, IrType type, bool writes,
      Dictionary<IrArgument, Address> bindings, HashSet<Access> accesses) {
    if (!_TryPointer(module, pointer, bindings, out var address)
        || !Equals(address.Root.ValueType, type))
      return false;
    accesses.Add(new(address, type, writes));
    return true;
  }

  internal static bool IsSafeIntegerOperation(IrInstruction instruction) => instruction switch {
    IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
      or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } binary => _IsInteger(binary.Type),
    IrCmp cmp => _IsInteger(cmp.Lhs.Type) && _IsInteger(cmp.Rhs.Type),
    IrCast { Op: IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt } cast
      => _IsInteger(cast.Value.Type) && _IsInteger(cast.Type),
    _ => false,
  };

  private static bool _IsInteger(IrType type) => type.IsInteger && type.Bits is 1 or 8 or 16 or 32 or 64;

  private static bool _TryPointer(IrModule module, IrValue pointer,
      Dictionary<IrArgument, Address> bindings, out Address address, int depth = 0) {
    address = default;
    if (depth >= 16 || !Equals(pointer.Type, IrType.Ptr))
      return false;
    if (pointer is IrArgument argument)
      return bindings.TryGetValue(argument, out address);
    if (pointer is IrGlobalVariable global) {
      if (!module.Globals.Contains(global) || global.HasConstantInitializer || global.Count <= 0
          || !_IsInteger(global.ValueType) || global.ValueType.Bits == 1)
        return false;
      address = new(global, 0);
      return true;
    }
    if (pointer is not IrGep gep || gep.ByteOffset is not IrConstantInt index
        || !_IsInteger(index.Type) || index.Value < 0
        || (index.Type.Bits < 64 && index.Value >= (1L << (index.Type.Bits - 1)))
        || !_TryPointer(module, gep.BasePtr, bindings, out var basis, depth + 1)
        || IrAliasAnalysis.StorageBytes(basis.Root.ValueType) is not { } bytes)
      return false;

    if (gep.ElementType is not null && !Equals(gep.ElementType, basis.Root.ValueType))
      return false;
    var scale = gep.ElementType is null ? 1 : bytes;
    var offset = (Int128)basis.Offset + (Int128)index.Value * scale;
    if (offset % bytes != 0 || offset / bytes >= basis.Root.Count)
      return false;
    address = new(basis.Root, (long)offset);
    return true;
  }

  internal static void ApplyBatch(IrModule module, IrFunction dispatch, IrCall[] batch, ref int ordinal) {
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
      var arguments = original.Args.Select(arg => _Rematerialize(module, body, arg)).ToArray();
      body.Append(new IrCall(IrType.Void, original.Callee, arguments, original.Convention));
      body.Append(new IrRet());
    }

    batch[0].Parent!.InsertBefore(new IrCall(IrType.Void, dispatch, [
      new IrConstantInt(IrType.I64, 0), new IrConstantInt(IrType.I64, 1),
      new IrConstantInt(IrType.I64, batch.Length), helper,
    ]), batch[0]);
    foreach (var call in batch)
      call.EraseFromParent();
  }

  private static IrValue _Rematerialize(IrModule module, IrBasicBlock block, IrValue argument) {
    if (argument is IrConstantInt)
      return argument;
    if (!_TryPointer(module, argument, new Dictionary<IrArgument, Address>(), out var address))
      throw new InvalidOperationException("task actual was not proven rematerializable");
    return address.Offset == 0 ? address.Root
      : block.Append(new IrGep(address.Root, new IrConstantInt(IrType.I64, address.Offset)));
  }
}
