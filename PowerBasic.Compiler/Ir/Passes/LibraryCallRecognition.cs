using PowerBasic.Compiler.Runtime.Portable;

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
  private const string _MEMMOVE_FORWARD = "rt_memmove_forward";
  private const string _MEMMOVE_BACKWARD = "rt_memmove_backward";
  private const string _MEM_SCAN = "rt_mem_scan";
  private const string _MUL_POW = "pb_o0330_mul_pow";

  private readonly record struct Range(IrValue Root, long Start, long Length) {
    public long End => this.Start + this.Length;
  }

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
        if (TryReplace(module, function, loop) || TryCompare(module, function, loop)
            || TryScan(module, function, loop) || TryPower(module, function, loop))
          ++replaced;
      }
    }
    return replaced;
  }

  private static bool TryProgression(CountedLoop loop, bool allowDescending, out IrConstantInt initial,
      out IrBinary next) {
    initial = null!;
    next = null!;
    if (loop.Preheader.Terminator is not IrBr branch || !ReferenceEquals(branch.Target, loop.Header)
        || !loop.TryConstantProgression(out var start, out var step)
        || step.Value != 1 && (!allowDescending || step.Value != -1)
        || start.Value < 0 || loop.Trips <= 0 || loop.Trips > short.MaxValue
        || loop.Counter.Type.Bits is not (8 or 16 or 32 or 64))
      return false;
    var max = loop.Counter.Type.Bits == 64 ? long.MaxValue : (1L << (loop.Counter.Type.Bits - 1)) - 1;
    var min = -max - 1;
    if (start.Value > max || (step.Value > 0 ? start.Value > max - loop.Trips : start.Value - loop.Trips < min))
      return false;
    initial = start;
    next = (IrBinary)loop.Counter.IncomingFrom(loop.Latch)!;
    return ReferenceEquals(next.Parent, loop.Latch);
  }

  private static bool TryReplace(IrModule module, IrFunction function, CountedLoop loop) {
    if (!TryProgression(loop, true, out var initial, out var next) || loop.Exit.Phis.Any()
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

    Range? source = null;
    var intrinsic = _MEMSET;
    IrValue? fill = null;
    if (store.Value is IrLoad load && load.Parent is { } loadBlock && loop.Region.Contains(loadBlock)) {
      if (ReferenceEquals(loadBlock, loop.Header) || !dominators.Dominates(loadBlock, storeBlock)
          || load.IsDeviceRead || !TryRange(load.Pointer, type, loop, initial, allowed, out var copyBase)
          || CopyRoutine(target, copyBase, ((IrConstantInt)next.Rhs).Value > 0) is not { } routine)
        return false;
      source = copyBase;
      intrinsic = routine;
      allowed.Add(load);
    } else if (DefinedInside(store.Value, loop.Region) || !TryFillByte(store.Value, out fill))
      return false;

    if (!IsExactRegion(loop, allowed))
      return false;

    var length = new IrConstantInt(IrType.I32, target.Length);
    var callee = MemoryIntrinsic(module, intrinsic);
    var destination = Start(loop, target.Root, target.Start);
    var value = source is { } range ? Start(loop, range.Root, range.Start) : fill!;
    IrValue[] args = intrinsic is _MEMMOVE_FORWARD or _MEMMOVE_BACKWARD
      ? [destination, value, length]
      : [destination, value, length, new IrConstantInt(IrType.I1, 0)];
    loop.Preheader.InsertBefore(new IrCall(IrType.Void, callee, args), loop.Preheader.Terminator!);
    ReplaceRegion(function, loop);
    return true;
  }

  private static bool TryCompare(IrModule module, IrFunction function, CountedLoop loop) {
    if (!TryProgression(loop, false, out var initial, out var next)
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
      [Start(loop, left.Root, left.Start), Start(loop, right.Root, right.Start),
        new IrConstantInt(IrType.I32, loop.Trips)]), anchor);
    var matches = loop.Preheader.InsertBefore(new IrCmp(IrCmpPred.Eq, call, new IrConstantInt(IrType.I32, 0)), anchor);
    result.ReplaceAllUsesWith(matches);
    result.EraseFromParent();
    ReplaceRegion(function, loop);
    return true;
  }

  private static bool TryScan(IrModule module, IrFunction function, CountedLoop loop) {
    if (!TryProgression(loop, false, out var initial, out var next)
        || loop.Trips > short.MaxValue || initial.Value + loop.Trips > short.MaxValue
        || loop.Region.Count != 3 || loop.Header.Terminator is not IrCondBr headerBranch
        || headerBranch.IfTrue is not { } body || ReferenceEquals(body, loop.Latch)
        || body.Terminator is not IrCondBr { Condition: IrCmp { Pred: IrCmpPred.Eq } found } branch
        || !ReferenceEquals(branch.IfTrue, loop.Exit) || !ReferenceEquals(branch.IfFalse, loop.Latch)
        || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, loop.Header)
        || body.Predecessors.Count() != 1 || loop.Latch.Predecessors.Count() != 1
        || loop.Exit.Predecessors.Count() != 2 || loop.Exit.Phis.Any())
      return false;

    if (found.Lhs is not IrLoad load || load.IsDeviceRead || !ReferenceEquals(load.Parent, body)
        || !load.Type.SameStorage(IrType.I8) || !found.Rhs.Type.SameStorage(IrType.I8)
        || DefinedInside(found.Rhs, loop.Region))
      return false;

    var allowed = LoopInstructions(loop, next);
    allowed.UnionWith([load, found]);
    if (!TryRange(load.Pointer, load.Type, loop, initial, allowed, out var range)
        || !IsExactRegion(loop, allowed, loop.Counter))
      return false;

    var callee = module.FindFunction(_MEM_SCAN) ?? module.AddFunction(new IrFunction(_MEM_SCAN, IrType.I32, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I8, 1), new IrArgument(IrType.I32, 2),
    ]));
    var anchor = loop.Preheader.Terminator!;
    IrValue index = loop.Preheader.InsertBefore(new IrCall(IrType.I32, callee,
      [Start(loop, range.Root, range.Start), found.Rhs, new IrConstantInt(IrType.I32, range.Length)]), anchor);
    var counterType = loop.Counter.Type;
    if (counterType.Bits != 32)
      index = loop.Preheader.InsertBefore(new IrCast(counterType.Bits < 32 ? IrCastOp.Trunc : IrCastOp.ZExt,
        index, counterType), anchor);
    if (!initial.IsZero)
      index = loop.Preheader.InsertBefore(new IrBinary(IrBinaryOp.Add, index, initial), anchor);
    loop.Counter.ReplaceAllUsesWith(index);
    ReplaceRegion(function, loop);
    return true;
  }

  private static bool TryPower(IrModule module, IrFunction function, CountedLoop loop) {
    if (!TryProgression(loop, false, out _, out var next) || loop.Trips < 16
        || loop.Exit.Phis.Any() || !HasSingleIterationControlFlow(loop)
        || loop.Header.Phis.Where(phi => !ReferenceEquals(phi, loop.Counter)).ToList() is not [var accumulator]
        || !accumulator.Type.IsInteger || accumulator.Type.Bits is not (8 or 16 or 32)
        || accumulator.IncomingFrom(loop.Preheader) is not { } start || DefinedInside(start, loop.Region)
        || accumulator.IncomingFrom(loop.Latch) is not IrBinary { Op: IrBinaryOp.Mul } product
        || !ReferenceEquals(product.Lhs, accumulator) || DefinedInside(product.Rhs, loop.Region)
        || product.Parent is not { } productBlock || !loop.Region.Contains(productBlock)
        || ReferenceEquals(productBlock, loop.Header)
        || IrDominators.Build(function) is not { } dominators || !dominators.Dominates(productBlock, loop.Latch))
      return false;

    var allowed = LoopInstructions(loop, next);
    allowed.UnionWith([accumulator, product]);
    if (accumulator.Users.Any(user => user.Parent is { } block && loop.Region.Contains(block)
          && !ReferenceEquals(user, product))
        || !accumulator.Users.Any(user => user.Parent is { } block && !loop.Region.Contains(block))
        || !IsExactRegion(loop, allowed, accumulator))
      return false;

    var anchor = loop.Preheader.Terminator!;
    var callee = PowerRoutine(module);
    IrValue result = loop.Preheader.InsertBefore(new IrCall(IrType.I32, callee, [
      Widen(start), Widen(product.Rhs), new IrConstantInt(IrType.I32, loop.Trips),
    ]), anchor);
    if (accumulator.Type.Bits != 32)
      result = loop.Preheader.InsertBefore(new IrCast(IrCastOp.Trunc, result, accumulator.Type), anchor);
    accumulator.ReplaceAllUsesWith(result);
    ReplaceRegion(function, loop);
    return true;

    IrValue Widen(IrValue value) => value.Type.Bits == 32 ? value
      : loop.Preheader.InsertBefore(new IrCast(IrCastOp.ZExt, value, IrType.I32), anchor);
  }

  private static IrFunction PowerRoutine(IrModule module) {
    if (module.FindFunction(_MUL_POW) is { } existing)
      return existing;
    // Ordinary IR, like WideIntegerHelpers: one implementation shared by every target.
    var fn = module.AddFunction(new IrFunction(_MUL_POW, IrType.I32, [
      new IrArgument(IrType.I32, 0), new IrArgument(IrType.I32, 1), new IrArgument(IrType.I32, 2),
    ]) { NoInline = true });
    fn.MayGainCallers = true;
    var w = new IrWriter(fn, IrType.I32);
    var result = w.Variable(IrType.I32, fn.Parameters[0]);
    var factor = w.Variable(IrType.I32, fn.Parameters[1]);
    var remaining = w.Variable(IrType.I32, fn.Parameters[2]);
    // Congruence modulo 2^32 commutes with truncation to any smaller power-of-two width.
    w.While(() => w.Cmp(IrCmpPred.Ne, remaining.Get(), w.I32(0)), () => {
      w.If(w.Cmp(IrCmpPred.Ne, w.B.And(remaining.Get(), w.I32(1)), w.I32(0)),
        () => result.Set(w.B.Mul(result.Get(), factor.Get())));
      factor.Set(w.B.Mul(factor.Get(), factor.Get()));
      remaining.Set(w.B.Binary(IrBinaryOp.LShr, remaining.Get(), w.I32(1)));
    });
    w.B.Ret(result.Get());
    Mem2Reg.Run(fn);
    return fn;
  }

  private static HashSet<IrInstruction> LoopInstructions(CountedLoop loop, IrBinary next) {
    var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) { loop.Counter, loop.Test, next };
    foreach (var block in loop.Region)
      if (block.Terminator is { } terminator)
        allowed.Add(terminator);
    return allowed;
  }

  private static bool IsExactRegion(CountedLoop loop, HashSet<IrInstruction> allowed, IrInstruction? liveOut = null)
    => loop.Region.All(block => block.Instructions.All(allowed.Contains))
      && allowed.All(instruction => ReferenceEquals(instruction, liveOut) || instruction.Type.IsVoid || instruction.Users.All(user =>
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
      HashSet<IrInstruction> allowed, out Range range) {
    range = default;
    if (!type.IsInteger || type.Bits is not (8 or 16 or 32 or 64)
        || pointer is not IrGep indexed || !DefinedInside(indexed, loop.Region)
        || DefinedInside(indexed.BasePtr, loop.Region)
        || indexed.ElementType is { } element && !element.SameStorage(type))
      return false;

    var width = type.Bits / 8;
    var elementWidth = indexed.ElementType is null ? 1 : width;
    var descending = ((IrConstantInt)((IrBinary)loop.Counter.IncomingFrom(loop.Latch)!).Rhs).Value < 0;
    var low = descending ? initial.Value - (loop.Trips - 1) : initial.Value;
    var high = descending ? initial.Value : initial.Value + loop.Trips - 1;
    if (low < 0 || high > short.MaxValue
        || !TryAffineIndex(indexed.ByteOffset, loop, low, high, allowed, 0, out var scale, out var offset)
        || scale * elementWidth != width)
      return false;

    var root = indexed.BasePtr;
    decimal displacement = 0;
    if (root is IrGep { ByteOffset: IrConstantInt fixedIndex } fixedOffset) {
      var fixedWidth = fixedOffset.ElementType is null ? 1
        : fixedOffset.ElementType.IsInteger && fixedOffset.ElementType.Bits is 8 or 16 or 32 or 64
          ? fixedOffset.ElementType.Bits / 8 : 0;
      if (!IsSignedConstant(fixedIndex) || fixedIndex.Value < 0 || fixedWidth == 0
          || DefinedInside(fixedOffset.BasePtr, loop.Region))
        return false;
      displacement = (decimal)fixedIndex.Value * fixedWidth;
      root = fixedOffset.BasePtr;
    }

    var capacity = StorageBytes(root);
    var first = displacement + (scale * low + offset) * elementWidth;
    var end = first + loop.Trips * width;
    if (displacement > capacity || first < 0 || end > short.MaxValue || end > capacity)
      return false;

    allowed.Add(indexed);
    range = new Range(root, (long)first, loop.Trips * width);
    return true;
  }

  private static bool IsSignedConstant(IrConstantInt constant)
    => constant.Type.IsInteger && constant.Type.Bits is 8 or 16 or 32 or 64
      && CountedLoop.Truncate(constant.Type, constant.Value) == constant.Value;

  // Match a small affine expression and prove every intermediate result fits the signed GEP index.
  // Constants and depth are bounded to keep the arithmetic itself exact and cheap.
  private static bool TryAffineIndex(IrValue value, CountedLoop loop, long low, long high,
      HashSet<IrInstruction> allowed, int depth, out decimal scale, out decimal offset) {
    scale = 1;
    offset = 0;
    if (ReferenceEquals(value, loop.Counter))
      return true;
    if (depth >= 3 || value is not IrBinary binary || !DefinedInside(binary, loop.Region)
        || !binary.Type.SameStorage(loop.Counter.Type)
        || binary.Op is not (IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul))
      return false;
    var (variable, other) = (binary.Lhs, binary.Rhs);
    if (other is not IrConstantInt && binary.Op is IrBinaryOp.Add or IrBinaryOp.Mul)
      (variable, other) = (other, variable);
    if (other is not IrConstantInt constant || !IsSignedConstant(constant)
        || constant.Value is < short.MinValue or > short.MaxValue
        || !constant.Type.SameStorage(binary.Type)
        || !TryAffineIndex(variable, loop, low, high, allowed, depth + 1, out scale, out offset))
      return false;

    switch (binary.Op) {
      case IrBinaryOp.Add: offset += constant.Value; break;
      case IrBinaryOp.Sub: offset -= constant.Value; break;
      case IrBinaryOp.Mul:
        scale *= constant.Value;
        offset *= constant.Value;
        break;
    }
    var a = scale * low + offset;
    var b = scale * high + offset;
    var max = binary.Type.Bits == 64 ? long.MaxValue : (1L << (binary.Type.Bits - 1)) - 1;
    if (Math.Min(a, b) < -max - 1 || Math.Max(a, b) > max)
      return false;
    allowed.Add(binary);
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

  private static string? CopyRoutine(Range target, Range source, bool forward) {
    // TryRange admits only compiler-owned allocations/globals. Distinct objects cannot overlap.
    if (!ReferenceEquals(target.Root, source.Root))
      return _MEMCPY;
    if (target.End <= source.Start || source.End <= target.Start)
      return _MEMCPY;
    // A traversal toward the unread side can propagate overwritten bytes. Only the direction
    // moving away from the unread source is snapshot-equivalent.
    if (forward && target.Start < source.Start)
      return _MEMMOVE_FORWARD;
    return !forward && target.Start > source.Start ? _MEMMOVE_BACKWARD : null;
  }

  private static IrFunction MemoryIntrinsic(IrModule module, string name) {
    if (module.FindFunction(name) is { } existing)
      return existing;
    if (name is _MEMMOVE_FORWARD or _MEMMOVE_BACKWARD)
      return module.AddFunction(new IrFunction(name, IrType.Void, [
        new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1), new IrArgument(IrType.I32, 2),
      ]));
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
