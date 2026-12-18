using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Runtime.Portable;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0330/O0229 — recognizes canonical counted contiguous fill/copy, word copy and byte equality loops and replaces
/// them with the existing LLVM memory intrinsics. The matcher is deliberately narrower than a general loop-idiom pass: unit positive stride, proven in-bounds storage, no extra effects,
/// and memcpy only when distinct storage objects prove non-overlap.
/// </summary>
public static partial class LibraryCallRecognition {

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
  public static int Run(IrModule module) => Run(module, null);

  /// <summary>Also recognizes proven word-zero fills when a target supplies a minimum byte count.</summary>
  public static int Run(IrModule module, int? minimumWordZeroFillBytes) {
    ArgumentNullException.ThrowIfNull(module);
    var replaced = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList()) {
        if (header.Parent is null || CountedLoop.Match(function, header) is not { } loop)
          continue;
        if (TryReplace(module, function, loop) || TryReplaceWord(module, function, loop, minimumWordZeroFillBytes)
            || TryCompare(module, function, loop)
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
        || !loop.HasSingleIterationControlFlow() || IrDominators.Build(function) is not { } dominators)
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

  /// <summary>
  /// O0229 and the target-gated word-zero fill: the forms the general range matcher above leaves alone
  /// - a word copy whose counter is read after the loop, and a zero fill whose byte-scaled index
  /// induction-variable simplification already turned into its own recurrence.
  /// </summary>
  private static bool TryReplaceWord(IrModule module, IrFunction function, CountedLoop loop, int? minimumWordZeroFillBytes) {
    if (loop.Preheader.Terminator is not IrBr preBranch || !ReferenceEquals(preBranch.Target, loop.Header)
        || loop.Exit.Phis.Any() || loop.Counter.IncomingFrom(loop.Preheader) is not IrConstantInt initial
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary { Op: IrBinaryOp.Add } next
        || !ReferenceEquals(next.Lhs, loop.Counter) || next.Rhs is not IrConstantInt { Value: 1 })
      return false;

    if (!loop.HasSingleIterationControlFlow() || IrDominators.Build(function) is not { } dominators)
      return false;

    var stores = loop.Region.SelectMany(block => block.Instructions).OfType<IrStore>().ToList();
    if (stores.Count != 1)
      return false;
    var store = stores[0];
    if (store.Parent is not { } storeBlock || ReferenceEquals(storeBlock, loop.Header)
        || !dominators.Dominates(storeBlock, loop.Latch))
      return false;
    // A word store is either a disjoint word copy or, below, a proven word-zero fill.
    if (store.Value.Type.SameStorage(IrType.I16)
        && TryReplaceWordCopy(module, function, loop, initial, next, store, storeBlock, dominators))
      return true;

    var addressInstructions = new List<IrInstruction>();
    if (TryIndexedByte(store.Pointer, loop.Counter, out _, out _) || minimumWordZeroFillBytes is not { } minimum
        || !TryIndexedZeroWord(store, loop, initial, minimum, addressInstructions, out var targetBase, out var targetGep)
        || DefinedInside(targetBase, loop.Region))
      return false;

    var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) {
      loop.Counter, loop.Test, next, store, targetGep,
    };
    allowed.UnionWith(addressInstructions);
    foreach (var block in loop.Region)
      if (block.Terminator is { } terminator)
        allowed.Add(terminator);
    if (loop.Region.SelectMany(block => block.Instructions).Any(instruction => !allowed.Contains(instruction)))
      return false;
    foreach (var instruction in allowed)
      if (!instruction.Type.IsVoid && instruction.Users.Any(user => user.Parent is not null && !loop.Region.Contains(user.Parent)))
        return false;

    var callee = MemoryIntrinsic(module, _MEMSET);
    IrValue[] args = [Start(loop, targetBase, new IrConstantInt(IrType.I32, initial.Value * 2)),
      new IrConstantInt(IrType.I8, 0), new IrConstantInt(IrType.I32, loop.Trips * 2), new IrConstantInt(IrType.I1, 0)];
    loop.Preheader.InsertBefore(new IrCall(IrType.Void, callee, args), preBranch);
    ReplaceRegion(function, loop);
    return true;
  }

  private static bool TryReplaceWordCopy(IrModule module, IrFunction function, CountedLoop loop,
      IrConstantInt initial, IrBinary next, IrStore store, IrBasicBlock storeBlock, IrDominators dominators) {
    if (loop.Counter.Type.IsUnsigned || loop.Test.Pred is not (IrCmpPred.Slt or IrCmpPred.Sle)
        || loop.Trips > ushort.MaxValue / 2 || !Fits(loop.Counter.Type, initial.Value + loop.Trips)
        || store.Value is not IrLoad { IsDeviceRead: false } load || load.Parent is not { } loadBlock
        || !loop.Region.Contains(loadBlock) || ReferenceEquals(loadBlock, loop.Header)
        || !dominators.Dominates(loadBlock, storeBlock) || load.Users.Count != 1
        || !ReferenceEquals(load.Users[0], store))
      return false;

    var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) {
      loop.Counter, loop.Test, next, store, load,
    };
    foreach (var block in loop.Region)
      if (block.Terminator is { } terminator)
        allowed.Add(terminator);
    if (!TryWordRange(store.Pointer, loop, initial.Value, allowed, out var targetBase, out var targetOffset)
        || !TryWordRange(load.Pointer, loop, initial.Value, allowed, out var sourceBase, out var sourceOffset)
        || !ProvenDisjoint(targetBase, sourceBase)
        || loop.Region.SelectMany(block => block.Instructions).Any(instruction => !allowed.Contains(instruction)))
      return false;

    foreach (var instruction in allowed)
      if (!ReferenceEquals(instruction, loop.Counter) && !instruction.Type.IsVoid
          && instruction.Users.Any(user => user.Parent is not null && !loop.Region.Contains(user.Parent)))
        return false;

    var final = new IrConstantInt(loop.Counter.Type, initial.Value + loop.Trips);
    foreach (var user in loop.Counter.Users.ToList())
      if (user.Parent is { } parent && !loop.Region.Contains(parent))
        user.ReplaceOperand(loop.Counter, final);

    var branch = (IrBr)loop.Preheader.Terminator!;
    var target = ByteStart(loop, targetBase, targetOffset);
    var source = ByteStart(loop, sourceBase, sourceOffset);
    loop.Preheader.InsertBefore(new IrCall(IrType.Void, MemoryIntrinsic(module, _MEMCPY), [
      target, source, new IrConstantInt(IrType.I32, loop.Trips * 2), new IrConstantInt(IrType.I1, 0),
    ]), branch);
    branch.Target = loop.Exit;
    foreach (var block in loop.Region.ToList())
      function.RemoveBlock(block);
    return true;
  }

  private static IrValue ByteStart(CountedLoop loop, IrValue basePointer, long offset)
    => offset == 0 ? basePointer : loop.Preheader.InsertBefore(
      new IrGep(basePointer, new IrConstantInt(IrType.I32, offset)), loop.Preheader.Terminator!);

  private static bool TryWordRange(IrValue pointer, CountedLoop loop, long start,
      HashSet<IrInstruction> allowed, out IrValue basePointer, out long offset) {
    basePointer = null!;
    offset = 0;
    if (pointer is not IrGep gep || gep.BasePtr.Type.IsFarPointer || DefinedInside(gep.BasePtr, loop.Region))
      return false;
    var capacity = gep.BasePtr switch {
      IrAlloca alloca when alloca.Allocated.SameStorage(IrType.I16) => alloca.Count,
      IrGlobalVariable global when global.ValueType.SameStorage(IrType.I16) => global.Count,
      _ => 0,
    };
    if (capacity <= 0 || !TryAffine(gep.ByteOffset, loop.Counter, start, start + loop.Trips, allowed,
        out var first, out var end))
      return false;
    if (gep.ElementType is { } element) {
      if (!element.SameStorage(IrType.I16))
        return false;
      first *= 2;
      end *= 2;
    }
    // The exclusive end is also evaluated to prove the stride, even for a single iteration.
    // The DOS ABI passes a byte count in CX and may not cross a segment boundary.
    if (first < 0 || end - first != loop.Trips * 2 || end > Math.Min(capacity * 2L, 65536L))
      return false;
    allowed.Add(gep);
    basePointer = gep.BasePtr;
    offset = first;
    return true;
  }

  /// <summary>
  /// Accept only affine expressions with constant operands and value-preserving casts. Every
  /// intermediate is linear and representable at both endpoints, hence cannot wrap between them.
  /// </summary>
  private static bool TryAffine(IrValue value, IrPhi counter, long start, long end,
      HashSet<IrInstruction> allowed, out long first, out long last) {
    first = start;
    last = end;
    if (ReferenceEquals(value, counter))
      return Fits(value.Type, first) && Fits(value.Type, last);
    if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast) {
      if (!TryAffine(cast.Value, counter, start, end, allowed, out first, out last)
          || cast.Op == IrCastOp.ZExt && Math.Min(first, last) < 0
          || cast.Op == IrCastOp.SExt && cast.Value.Type.IsUnsigned
            && Math.Max(first, last) >= (1L << (cast.Value.Type.Bits - 1)))
        return false;
    } else if (value is IrBinary binary) {
      var variable = binary.Lhs;
      var constant = binary.Rhs as IrConstantInt;
      if (constant is null && binary.Op is IrBinaryOp.Add or IrBinaryOp.Mul) {
        variable = binary.Rhs;
        constant = binary.Lhs as IrConstantInt;
      }
      if (constant is null || !Fits(constant.Type, constant.Value)
          || !TryAffine(variable, counter, start, end, allowed, out first, out last))
        return false;
      var c = constant.Value;
      switch (binary.Op) {
        case IrBinaryOp.Add: first += c; last += c; break;
        case IrBinaryOp.Sub: first -= c; last -= c; break;
        case IrBinaryOp.Mul when c == 2:
        case IrBinaryOp.Shl when c == 1: first *= 2; last *= 2; break;
        default: return false;
      }
    } else
      return false;
    if (!Fits(value.Type, first) || !Fits(value.Type, last))
      return false;
    allowed.Add((IrInstruction)value);
    return true;
  }

  private static bool Fits(IrType type, long value) {
    if (!type.IsInteger || type.Bits is not (8 or 16 or 32))
      return false;
    return type.IsUnsigned
      ? value >= 0 && value <= (1L << type.Bits) - 1
      : value >= -(1L << (type.Bits - 1)) && value < (1L << (type.Bits - 1));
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
        || loop.Exit.Phis.Any() || !loop.HasSingleIterationControlFlow()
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

  private static IrValue Start(CountedLoop loop, IrValue basePointer, long offset) {
    if (offset == 0)
      return basePointer;
    return loop.Preheader.InsertBefore(new IrGep(basePointer,
      new IrConstantInt(IrType.I32, offset)), loop.Preheader.Terminator!);
  }

  private static IrValue Start(CountedLoop loop, IrValue basePointer, IrConstantInt initial) {
    if (initial.IsZero)
      return basePointer;
    return loop.Preheader.InsertBefore(new IrGep(basePointer,
      new IrConstantInt(initial.Type, initial.Value), IrType.I8), loop.Preheader.Terminator!);
  }

  private static bool TryIndexedByte(IrValue pointer, IrPhi counter, out IrValue basePointer, out IrGep gep) {
    if (pointer is IrGep indexed && ReferenceEquals(indexed.ByteOffset, counter)
        && (indexed.ElementType is null || indexed.ElementType.SameStorage(IrType.I8))) {
      basePointer = indexed.BasePtr;
      gep = indexed;
      return true;
    }
    basePointer = null!;
    gep = null!;
    return false;
  }

  // Match the source lowering's byte-scaled GEP as well as a typed word GEP.
  // Positive, non-wrapping indices and an owned range are necessary: unlike a byte loop,
  // multiplying a narrow counter may otherwise wrap before the address is formed.
  private static bool TryIndexedZeroWord(IrStore store, CountedLoop loop, IrConstantInt initial,
      int minimumBytes, List<IrInstruction> addressInstructions, out IrValue targetBase, out IrGep targetGep) {
    targetBase = null!;
    targetGep = null!;
    if (store.Value is not IrConstantInt { Type: { IsInteger: true, Bits: 16 }, Value: 0 }
        || store.Pointer is not IrGep gep || initial.Value < 0
        || loop.Counter.Type is not { IsInteger: true, Signed: true, Bits: 16 or 32 }
        || loop.Trips * 2 < minimumBytes || loop.Trips * 2 > ushort.MaxValue
        || initial.Value + loop.Trips > ushort.MaxValue / 2
        || initial.Value + loop.Trips > (loop.Counter.Type.Bits == 16 ? short.MaxValue : int.MaxValue)
        || !new IrPointerIdentityAnalysis().ContainsOwnedIntegerRange(gep.BasePtr, initial.Value * 2, loop.Trips * 2))
      return false;

    var index = gep.ByteOffset;
    if (gep.ElementType is null && index is IrPhi carried) {
      // Induction-variable simplification may already have turned the byte scaling into a
      // second recurrence. Both first value and step must agree with the original counter.
      if (!ReferenceEquals(carried.Parent, loop.Header) || carried.Type is not { IsInteger: true, Bits: >= 32 }
          || carried.IncomingFrom(loop.Preheader) is not IrConstantInt first || first.Value != initial.Value * 2
          || carried.IncomingFrom(loop.Latch) is not IrBinary { Op: IrBinaryOp.Add } advance
          || !ReferenceEquals(advance.Lhs, carried) || advance.Rhs is not IrConstantInt { Value: 2 }
          || !DefinedInside(advance, loop.Region))
        return false;
      addressInstructions.Add(carried);
      addressInstructions.Add(advance);
      index = loop.Counter;
    } else if (gep.ElementType is null) {
      if (index is not IrBinary { Type: { IsInteger: true, Bits: >= 32 } } scale)
        return false;
      index = scale switch {
        { Op: IrBinaryOp.Mul, Rhs: IrConstantInt { Value: 2 } } => scale.Lhs,
        { Op: IrBinaryOp.Mul, Lhs: IrConstantInt { Value: 2 } } => scale.Rhs,
        { Op: IrBinaryOp.Shl, Rhs: IrConstantInt { Value: 1 } } => scale.Lhs,
        _ => null!,
      };
      if (index is null)
        return false;
      addressInstructions.Add(scale);
    } else if (!gep.ElementType.SameStorage(IrType.I16))
      return false;

    if (index is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } cast
        && cast.Type.Bits > cast.Value.Type.Bits) {
      addressInstructions.Add(cast);
      index = cast.Value;
    }
    if (!ReferenceEquals(index, loop.Counter))
      return false;

    // The existing region-use check must see only loop-local address arithmetic.
    if (addressInstructions.Any(instruction => !DefinedInside(instruction, loop.Region)))
      return false;
    targetBase = gep.BasePtr;
    targetGep = gep;
    return true;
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
