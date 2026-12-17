namespace PowerBasic.Compiler.Ir.Passes;

public static partial class PackedLoopVectorization {
  internal const string GatherKernel = "pbc.gather.u8.i32";

  // The runtime ISA probe is serializing, so a short loop cannot amortize it.
  private const int MinimumGatherTrip = 256;

  /// <summary>Selects byte-indexed dword gathers for the flat native x64 emitter only.</summary>
  public static int RunGather(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm
        || function.Module is not { OptimizeForSpeed: true, OwnsGlobalStorageLayout: true } module)
      return 0;
    var made = 0;
    foreach (var header in function.Blocks.ToList())
      if (ReferenceEquals(header.Parent, function) && MatchGather(function, header) is { } loop
          && Rewrite(module, function, header, loop))
        ++made;
    return made;
  }

  private static Loop? MatchGather(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 3 || header.Instructions[0] is not IrPhi counter
        || !ReferenceEquals(header.Instructions[1], compare)
        || counter.Type is not { IsInteger: true, Signed: true, Bits: 16 or 32 }
        || !ReferenceEquals(compare.Lhs, counter) || compare.Rhs is not IrConstantInt { Value: var limit }
        || compare.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt)
        || compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;
    var body = branch.IfTrue;
    var exit = branch.IfFalse;
    if (ReferenceEquals(body, header) || ReferenceEquals(exit, header) || ReferenceEquals(body, exit)
        || body.Terminator is not IrBr { Target: var back } || !ReferenceEquals(back, header)
        || body.Predecessors.Count() != 1 || function.AddressTakenBlocks().Contains(body)
        || function.AddressTakenBlocks().Contains(header))
      return null;
    var predecessors = header.Predecessors.ToList();
    if (predecessors.Count != 2 || !predecessors.Contains(body) || counter.IncomingBlocks.Count != 2)
      return null;
    var preheader = predecessors.Single(p => !ReferenceEquals(p, body));
    if (preheader.Terminator is not IrBr
        || counter.IncomingFrom(preheader) is not IrConstantInt { Value: var start }
        || counter.IncomingFrom(body) is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(next.Parent, body))
      return null;
    // Keep the existing packed ABI's signed-word count, and never elide a wrapping increment.
    if (start < 0 || start > short.MaxValue || limit < 0 || limit > short.MaxValue)
      return null;
    var last = compare.Pred == IrCmpPred.Sle ? limit : limit - 1;
    var trip = last - start + 1;
    if (last >= short.MaxValue || trip < MinimumGatherTrip)
      return null;
    if (MatchGatherBody(body, counter, start, trip) is not { } elements)
      return null;
    return new(preheader, [body], exit, counter, trip, last + 1, GatherKernel,
      elements.Destination, elements.Table, elements.Indices, null, start, compare.Pred == IrCmpPred.Sle);
  }

  private static (Element Destination, Element Table, Element Indices)? MatchGatherBody(
      IrBasicBlock body, IrPhi counter, long start, long trip) {
    if (body.Instructions.OfType<IrStore>().ToArray() is not [
        { Value: IrLoad { Type: { IsInteger: true, Bits: 32 }, IsDeviceRead: false } value } store]
        || body.Instructions.OfType<IrLoad>().Where(load => !ReferenceEquals(load, value)).ToArray() is not [
          { Type: { IsInteger: true, Signed: false, Bits: 8 }, IsDeviceRead: false } index])
      return null;
    foreach (var instruction in body.Instructions) {
      if (ReferenceEquals(instruction, store) || instruction is IrBr)
        continue;
      if (instruction is not (IrLoad or IrGep
          or IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl }
          or IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc })
          || instruction.Users.Any(user => !ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, counter)))
        return null;
    }
    if (GatherElement(store.Pointer, counter, start, trip, 4) is not { } destination
        || GatherElement(value.Pointer, index, 0, 256, 4) is not { } table
        || GatherElement(index.Pointer, counter, start, trip, 1) is not { } indices
        || ReferenceEquals(destination.Base, table.Base) || ReferenceEquals(destination.Base, indices.Base)
        || ReferenceEquals(table.Base, indices.Base))
      return null;
    return (destination, table, indices);
  }

  // Check every point of the bounded domain, not merely the first few samples of an expression.
  // This rejects non-affine offsets, narrowing wraps and signed byte extensions alike.
  private static Element? GatherElement(IrValue pointer, IrValue variable, long start, long count, int stride) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr.Type.IsFarPointer)
      return null;
    var capacity = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true } type, Count: var n } when type.Bits == stride * 8 => (long)n * stride,
      IrGlobalVariable { ValueType: { IsInteger: true } type, Count: var n } when type.Bits == stride * 8
        => (long)n * stride,
      _ => 0,
    };
    if (EvaluateGatherOffset(gep.ByteOffset, variable, start) is not { } first
        || first < 0 || first % stride != 0 || first + count * stride > capacity)
      return null;
    for (var lane = 1L; lane < count; ++lane)
      if (EvaluateGatherOffset(gep.ByteOffset, variable, start + lane) != first + lane * stride)
        return null;
    return new(gep.BasePtr, first);
  }

  private static long? EvaluateGatherOffset(IrValue value, IrValue variable, long at) {
    if (ReferenceEquals(value, variable))
      return at;
    if (value is IrConstantInt constant)
      return FitsGatherOffset(constant.Type, constant.Value) ? constant.Value : null;
    if (value is IrCast cast && EvaluateGatherOffset(cast.Value, variable, at) is { } operand) {
      if (cast.Op == IrCastOp.ZExt && operand < 0
          || cast.Op == IrCastOp.SExt && !FitsGatherOffset(IrType.Integer(cast.Value.Type.Bits), operand)
          || cast.Op is not (IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc))
        return null;
      return FitsGatherOffset(value.Type, operand) ? operand : null;
    }
    if (value is not IrBinary binary || EvaluateGatherOffset(binary.Lhs, variable, at) is not { } left
        || EvaluateGatherOffset(binary.Rhs, variable, at) is not { } right)
      return null;
    long? result = binary.Op switch {
      IrBinaryOp.Add => left + right,
      IrBinaryOp.Sub => left - right,
      IrBinaryOp.Mul => left * right,
      IrBinaryOp.Shl when right is >= 0 and < 32 => left << (int)right,
      _ => null,
    };
    return result is { } exact && FitsGatherOffset(value.Type, exact) ? exact : null;
  }

  private static bool FitsGatherOffset(IrType type, long value) {
    if (!type.IsInteger || type.Bits is < 2 or > 32 || value is < int.MinValue or > int.MaxValue)
      return false;
    var bound = 1L << (type.Signed ? type.Bits - 1 : type.Bits);
    return value >= (type.Signed ? -bound : 0) && value < bound;
  }
}
