namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0330 — recognizes canonical counted contiguous fill/copy and byte equality loops and replaces them with the existing LLVM
/// memory intrinsics. The matcher is deliberately narrower than a general loop-idiom pass: unit positive stride, proven in-bounds storage, no extra effects,
/// and memcpy only when distinct storage objects prove non-overlap.
/// </summary>
public static class LibraryCallRecognition {

  private const string _MEMCPY = "llvm.memcpy.p0.p0.i32";
  private const string _MEMSET = "llvm.memset.p0.i32";
  private const string _MEM_COMPARE = "rt_mem_compare";

  /// <summary>Recognizes library idioms in the module; returns the number of loops replaced.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var replaced = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList()) {
        if (header.Parent is null || CountedLoop.Match(function, header) is not { } loop)
          continue;
        if (TryReplace(module, function, loop) || TryCompare(module, function, loop))
          ++replaced;
      }
    }
    return replaced;
  }

  private static bool TryProgression(CountedLoop loop, out IrConstantInt initial, out IrBinary next) {
    initial = null!;
    next = null!;
    if (loop.Preheader.Terminator is not IrBr branch || !ReferenceEquals(branch.Target, loop.Header)
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1
        || start.Value < 0 || loop.Trips <= 0 || loop.Trips > ushort.MaxValue
        || loop.Counter.Type.Bits is not (8 or 16 or 32 or 64))
      return false;
    var max = loop.Counter.Type.Bits == 64 ? long.MaxValue : (1L << (loop.Counter.Type.Bits - 1)) - 1;
    if (start.Value > max - loop.Trips)
      return false;
    initial = start;
    next = (IrBinary)loop.Counter.IncomingFrom(loop.Latch)!;
    return ReferenceEquals(next.Parent, loop.Latch);
  }

  private static bool TryReplace(IrModule module, IrFunction function, CountedLoop loop) {
    if (!TryProgression(loop, out var initial, out var next) || loop.Exit.Phis.Any()
        || !HasSingleIterationControlFlow(loop) || IrDominators.Build(function) is not { } dominators)
      return false;

    var stores = loop.Region.SelectMany(block => block.Instructions).OfType<IrStore>().ToList();
    if (stores.Count != 1)
      return false;
    var store = stores[0];
    if (store.Parent is not { } storeBlock || ReferenceEquals(storeBlock, loop.Header)
        || !dominators.Dominates(storeBlock, loop.Latch))
      return false;

    var allowed = LoopInstructions(loop, next);
    allowed.Add(store);
    var type = store.Value.Type;
    if (!TryRange(store.Pointer, type, loop, initial, allowed, out var target))
      return false;

    IrValue? source = null;
    IrValue? fill = null;
    if (store.Value is IrLoad load && load.Parent is { } loadBlock && loop.Region.Contains(loadBlock)) {
      if (ReferenceEquals(loadBlock, loop.Header) || !dominators.Dominates(loadBlock, storeBlock)
          || load.IsDeviceRead || !TryRange(load.Pointer, type, loop, initial, allowed, out var copyBase)
          || !ProvenDisjoint(target, copyBase))
        return false;
      source = copyBase;
      allowed.Add(load);
    } else if (DefinedInside(store.Value, loop.Region) || !TryFillByte(store.Value, out fill))
      return false;

    if (!IsExactRegion(loop, allowed))
      return false;

    var length = new IrConstantInt(IrType.I32, loop.Trips * (type.Bits / 8));
    var offset = initial.Value * (type.Bits / 8);
    var callee = MemoryIntrinsic(module, source is null ? _MEMSET : _MEMCPY);
    var destination = Start(loop, target, offset);
    IrValue[] args = [destination, source is null ? fill! : Start(loop, source, offset),
      length, new IrConstantInt(IrType.I1, 0)];
    loop.Preheader.InsertBefore(new IrCall(IrType.Void, callee, args), loop.Preheader.Terminator!);
    ReplaceRegion(function, loop);
    return true;
  }

  private static bool TryCompare(IrModule module, IrFunction function, CountedLoop loop) {
    if (!TryProgression(loop, out var initial, out var next)
        || loop.Region.Count != 3 || loop.Header.Terminator is not IrCondBr headerBranch
        || headerBranch.IfTrue is not { } body || ReferenceEquals(body, loop.Latch)
        || body.Terminator is not IrCondBr { Condition: IrCmp { Pred: IrCmpPred.Eq } equal } branch
        || !ReferenceEquals(branch.IfTrue, loop.Latch) || !ReferenceEquals(branch.IfFalse, loop.Exit)
        || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, loop.Header)
        || body.Predecessors.Count() != 1 || loop.Latch.Predecessors.Count() != 1
        || loop.Exit.Predecessors.Count() != 2 || loop.Exit.Phis.ToList() is not [var result]
        || !result.Type.Equals(IrType.I1) || result.IncomingBlocks.Count != 2
        || result.IncomingFrom(loop.Header) is not IrConstantInt { Value: 1 }
        || result.IncomingFrom(body) is not IrConstantInt { Value: 0 })
      return false;

    if (equal.Lhs is not IrLoad a || equal.Rhs is not IrLoad b || a.IsDeviceRead || b.IsDeviceRead
        || !ReferenceEquals(a.Parent, body) || !ReferenceEquals(b.Parent, body)
        || !a.Type.SameStorage(IrType.I8) || !b.Type.SameStorage(IrType.I8))
      return false;

    var allowed = LoopInstructions(loop, next);
    allowed.UnionWith([a, b, equal]);
    if (!TryRange(a.Pointer, a.Type, loop, initial, allowed, out var left)
        || !TryRange(b.Pointer, b.Type, loop, initial, allowed, out var right)
        || !IsExactRegion(loop, allowed))
      return false;

    var callee = module.FindFunction(_MEM_COMPARE) ?? module.AddFunction(new IrFunction(_MEM_COMPARE, IrType.I32, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.I32, 2),
    ]));
    var anchor = loop.Preheader.Terminator!;
    var call = loop.Preheader.InsertBefore(new IrCall(IrType.I32, callee,
      [Start(loop, left, initial.Value), Start(loop, right, initial.Value),
        new IrConstantInt(IrType.I32, loop.Trips)]), anchor);
    var matches = loop.Preheader.InsertBefore(new IrCmp(IrCmpPred.Eq, call, new IrConstantInt(IrType.I32, 0)), anchor);
    result.ReplaceAllUsesWith(matches);
    result.EraseFromParent();
    ReplaceRegion(function, loop);
    return true;
  }

  private static HashSet<IrInstruction> LoopInstructions(CountedLoop loop, IrBinary next) {
    var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) { loop.Counter, loop.Test, next };
    foreach (var block in loop.Region)
      if (block.Terminator is { } terminator)
        allowed.Add(terminator);
    return allowed;
  }

  private static bool IsExactRegion(CountedLoop loop, HashSet<IrInstruction> allowed)
    => loop.Region.All(block => block.Instructions.All(allowed.Contains))
      && allowed.All(instruction => instruction.Type.IsVoid || instruction.Users.All(user =>
        user.Parent is null || loop.Region.Contains(user.Parent)));

  private static void ReplaceRegion(IrFunction function, CountedLoop loop) {
    ((IrBr)loop.Preheader.Terminator!).Target = loop.Exit;
    foreach (var block in loop.Region.ToList())
      function.RemoveBlock(block);
  }

  /// <summary>
  /// Proves that removing the region removes exactly one acyclic body execution per counted iteration.
  /// The header's false edge is the sole exit and the latch-to-header edge is the sole cycle.
  /// </summary>
  private static bool HasSingleIterationControlFlow(CountedLoop loop) {
    var indegree = loop.Region.ToDictionary<IrBasicBlock, IrBasicBlock, int>(
      block => block,
      _ => 0,
      ReferenceEqualityComparer.Instance);

    foreach (var block in loop.Region) {
      if (!ReferenceEquals(block, loop.Header)
          && block.Predecessors.Any(predecessor => !loop.Region.Contains(predecessor)))
        return false;                               // deleting the region would strand a side entrance
      if (block.Terminator is not { } terminator || terminator is IrRet or IrUnreachable)
        return false;                               // EXIT SUB/FUNCTION is observable control flow

      foreach (var successor in terminator.Successors) {
        if (!loop.Region.Contains(successor)) {
          if (!ReferenceEquals(block, loop.Header) || !ReferenceEquals(successor, loop.Exit))
            return false;                           // EXIT LOOP or another side exit
          continue;
        }
        if (ReferenceEquals(block, loop.Latch) && ReferenceEquals(successor, loop.Header))
          continue;                                // the one counted-loop backedge
        ++indegree[successor];
      }
    }

    // After removing the counted backedge, one iteration must be a DAG. Otherwise a store could run
    // more than once before the induction variable advances (an inner/self loop), which no single
    // memcpy/memset call can reproduce.
    var ready = new Queue<IrBasicBlock>(indegree.Where(pair => pair.Value == 0).Select(pair => pair.Key));
    var visited = 0;
    while (ready.Count > 0) {
      var block = ready.Dequeue();
      ++visited;
      foreach (var successor in block.Successors) {
        if (!loop.Region.Contains(successor)
            || ReferenceEquals(block, loop.Latch) && ReferenceEquals(successor, loop.Header))
          continue;
        if (--indegree[successor] == 0)
          ready.Enqueue(successor);
      }
    }
    return visited == loop.Region.Count;
  }

  private static IrValue Start(CountedLoop loop, IrValue basePointer, long offset) {
    if (offset == 0)
      return basePointer;
    return loop.Preheader.InsertBefore(new IrGep(basePointer,
      new IrConstantInt(IrType.I32, offset)), loop.Preheader.Terminator!);
  }

  private static bool TryRange(IrValue pointer, IrType type, CountedLoop loop, IrConstantInt initial,
      HashSet<IrInstruction> allowed, out IrValue basePointer) {
    basePointer = null!;
    if (!type.IsInteger || type.Bits is not (8 or 16 or 32 or 64)
        || pointer is not IrGep indexed || !DefinedInside(indexed, loop.Region)
        || DefinedInside(indexed.BasePtr, loop.Region))
      return false;
    var width = type.Bits / 8;
    var end = (initial.Value + loop.Trips) * (decimal)width;
    if (end > ushort.MaxValue || end > StorageBytes(indexed.BasePtr))
      return false;

    if (indexed.ElementType is { } element) {
      if (!element.SameStorage(type) || !ReferenceEquals(indexed.ByteOffset, loop.Counter))
        return false;
    } else if (width == 1) {
      if (!ReferenceEquals(indexed.ByteOffset, loop.Counter))
        return false;
    } else {
      if (indexed.ByteOffset is not IrBinary { Op: IrBinaryOp.Mul } scale
          || !ReferenceEquals(scale.Lhs, loop.Counter)
          || scale.Rhs is not IrConstantInt factor || factor.Value != width
          || !DefinedInside(scale, loop.Region)
          || end - width > (loop.Counter.Type.Bits == 64
            ? long.MaxValue : (1L << (loop.Counter.Type.Bits - 1)) - 1))
        return false;
      allowed.Add(scale);
    }
    allowed.Add(indexed);
    basePointer = indexed.BasePtr;
    return true;
  }

  private static long StorageBytes(IrValue value) => value switch {
    IrAlloca { Allocated.IsInteger: true } local when local.Allocated.Bits is 8 or 16 or 32 or 64
      => (long)local.Count * (local.Allocated.Bits / 8),
    IrGlobalVariable { ValueType.IsInteger: true, Bytes: null } global
      when global.ValueType.Bits is 8 or 16 or 32 or 64
      => (long)global.Count * (global.ValueType.Bits / 8),
    _ => 0,
  };

  private static bool TryFillByte(IrValue value, out IrValue? fill) {
    fill = value;
    if (value.Type.Bits == 8)
      return true;
    if (value is not IrConstantInt constant)
      return false;
    var bytes = constant.ZeroExtended;
    var low = bytes & 255;
    for (var shift = 8; shift < value.Type.Bits; shift += 8)
      if ((bytes >> shift & 255) != low)
        return false;
    fill = new IrConstantInt(IrType.I8, (long)low);
    return true;
  }

  private static bool DefinedInside(IrValue value, HashSet<IrBasicBlock> region)
    => value is IrInstruction { Parent: { } parent } && region.Contains(parent);

  private static bool ProvenDisjoint(IrValue left, IrValue right) {
    if (ReferenceEquals(left, right))
      return false;
    return (left, right) switch {
      (IrAlloca, IrAlloca) => true,
      (IrGlobalVariable, IrGlobalVariable) => true,
      (IrAlloca, IrGlobalVariable) or (IrGlobalVariable, IrAlloca) => true,
      _ => false,
    };
  }

  private static IrFunction MemoryIntrinsic(IrModule module, string name) {
    if (module.FindFunction(name) is { } existing)
      return existing;
    return name == _MEMCPY
      ? module.AddFunction(new IrFunction(name, IrType.Void, [
        new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
        new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
      ]))
      : module.AddFunction(new IrFunction(name, IrType.Void, [
        new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I8, 1),
        new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
      ]));
  }
}
