namespace PowerBasic.Compiler.Ir.Passes;

public static partial class LibraryCallRecognition {

  private const string _WORD_FILL = "rt_memfill16";

  /// <summary>Recognizes DOS word fills after scalar optimization, before address induction.</summary>
  public static int RunWordFills(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var replaced = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList())
        if (header.Parent is not null && CountedLoop.Match(function, header) is { } loop
            && TryReplaceWordFill(module, function, loop))
          ++replaced;
    }
    return replaced;
  }

  private static bool TryReplaceWordFill(IrModule module, IrFunction function, CountedLoop loop) {
    if (loop.Preheader.Terminator is not IrBr preBranch || !ReferenceEquals(preBranch.Target, loop.Header)
        || loop.Exit.Phis.Any() || loop.Trips is <= 0 or > 32767
        || loop.Test.Pred is not (IrCmpPred.Slt or IrCmpPred.Sle)
        || loop.Counter.Type.Bits is not (8 or 16 or 32)
        || !loop.TryConstantProgression(out var initial, out var step) || step.Value != 1
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary next
        || IrConstFold.Wrap(initial.Value, initial.Type) != initial.Value)
      return false;
    var final = initial.Value + loop.Trips;
    if (IrConstFold.Wrap(final, initial.Type) != final
        || !loop.HasSingleIterationControlFlow()
        || loop.Region.Any(function.AddressTakenBlocks().Contains)
        || IrDominators.Build(function) is not { } dominators)
      return false;

    var stores = loop.Region.SelectMany(block => block.Instructions).OfType<IrStore>().ToList();
    if (stores.Count != 1)
      return false;
    var store = stores[0];
    if (store.Value is not IrConstantInt { Type: { IsInteger: true, Bits: 16 } } fill
        || store.Parent is not { } storeBlock || ReferenceEquals(storeBlock, loop.Header)
        || !dominators.Dominates(storeBlock, loop.Latch)
        || store.Pointer is not IrGep gep || DefinedInside(gep.BasePtr, loop.Region)
        || gep.ElementType is { } element && !element.SameStorage(IrType.I16))
      return false;

    var count = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 16 } } alloca => alloca.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 16 }, HasConstantInitializer: false } global => global.Count,
      _ => 0,
    };
    if (count is <= 0 or > 32768)
      return false;

    var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) {
      loop.Counter, loop.Test, next, store, gep,
    };
    foreach (var block in loop.Region)
      if (block.Terminator is { } terminator)
        allowed.Add(terminator);

    // Check every actual displacement, including the integer widths of intermediate expressions.
    // Merely proving a stride at the first two iterations would miss an intervening wrap.
    long first = 0;
    for (long i = 0; i < loop.Trips; ++i) {
      if (EvaluateWordOffset(gep.ByteOffset, loop, i, allowed, 32) is not { } index)
        return false;
      var offset = gep.ElementType is null ? index : 2 * index;
      if (i == 0)
        first = offset;
      if (offset < 0 || offset + 2 > 2L * count || (offset & 1) != 0 || offset != first + 2 * i)
        return false;
    }

    if (loop.Region.SelectMany(block => block.Instructions).Any(instruction => !allowed.Contains(instruction)))
      return false;
    foreach (var instruction in allowed)
      if (!ReferenceEquals(instruction, loop.Counter) && !instruction.Type.IsVoid
          && instruction.Users.Any(user => user.Parent is not null && !loop.Region.Contains(user.Parent)))
        return false;

    var callee = module.FindFunction(_WORD_FILL) ?? module.AddFunction(new IrFunction(_WORD_FILL, IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I16, 1), new IrArgument(IrType.I16, 2),
    ]));
    IrValue destination = first == 0 ? gep.BasePtr : loop.Preheader.InsertBefore(
      new IrGep(gep.BasePtr, new IrConstantInt(IrType.I32, first)), preBranch);
    loop.Preheader.InsertBefore(new IrCall(IrType.Void, callee, [
      destination, new IrConstantInt(IrType.I16, (short)fill.Value), new IrConstantInt(IrType.I16, loop.Trips),
    ]), preBranch);

    var finalValue = new IrConstantInt(loop.Counter.Type, final);
    foreach (var user in loop.Counter.Users.ToList())
      if (user.Parent is { } block && !loop.Region.Contains(block))
        user.ReplaceOperand(loop.Counter, finalValue);
    preBranch.Target = loop.Exit;
    foreach (var block in loop.Region.ToList())
      function.RemoveBlock(block);
    return true;
  }

  private static long? EvaluateWordOffset(IrValue value, CountedLoop loop, long iteration,
      HashSet<IrInstruction> allowed, int depth) {
    if (depth <= 0 || !value.Type.IsInteger || value.Type.Bits is not (8 or 16 or 32))
      return null;
    if (value is IrConstantInt constant)
      return IrConstFold.Wrap(constant.Value, value.Type);
    if (value is not IrInstruction { Parent: { } block } instruction || !loop.Region.Contains(block))
      return null;
    allowed.Add(instruction);

    // Scalar induction simplification can introduce a second, scaled counter.
    if (value is IrPhi phi && ReferenceEquals(phi.Parent, loop.Header) && phi.IncomingBlocks.Count == 2
        && phi.IncomingFrom(loop.Preheader) is IrConstantInt start
        && phi.IncomingFrom(loop.Latch) is IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt delta } next
        && ReferenceEquals(next.Lhs, phi) && ReferenceEquals(next.Parent, loop.Latch)
        && Equals(start.Type, phi.Type) && Equals(delta.Type, phi.Type)) {
      allowed.Add(next);
      return IrConstFold.Wrap(unchecked(start.Value + delta.Value * iteration), phi.Type);
    }

    if (value is IrCast cast && EvaluateWordOffset(cast.Value, loop, iteration, allowed, depth - 1) is { } operand) {
      return cast.Op switch {
        IrCastOp.Trunc or IrCastOp.SExt => IrConstFold.Wrap(operand, cast.Type),
        IrCastOp.ZExt => IrConstFold.Wrap(operand & ((1L << cast.Value.Type.Bits) - 1), cast.Type),
        _ => null,
      };
    }

    if (value is not IrBinary binary
        || EvaluateWordOffset(binary.Lhs, loop, iteration, allowed, depth - 1) is not { } left
        || EvaluateWordOffset(binary.Rhs, loop, iteration, allowed, depth - 1) is not { } right)
      return null;
    long? result = binary.Op switch {
      IrBinaryOp.Add => unchecked(left + right),
      IrBinaryOp.Sub => unchecked(left - right),
      IrBinaryOp.Mul => unchecked(left * right),
      IrBinaryOp.Shl when right >= 0 && right < binary.Type.Bits => left << (int)right,
      _ => null,
    };
    return result is { } offset ? IrConstFold.Wrap(offset, binary.Type) : null;
  }
}
