namespace PowerBasic.Compiler.Ir.Passes;

public static partial class PackedLoopVectorization {

  private sealed record InterleavedLoop(string Kernel, Element Address);
  private sealed record StridedByte(IrValue Base, long First, long Stride, long Last, int Bytes);

  private static InterleavedLoop? MatchInterleaved(IrBasicBlock body, IrPhi counter,
      long start, long last, long trip, int width) {
    if (trip < 4 * width || start < short.MinValue || last >= short.MaxValue)
      return null;
    if (body.Instructions.OfType<IrStore>().ToList() is not [{ Value.Type: { IsInteger: true, Bits: 8 } } store])
      return null;
    foreach (var instruction in body.Instructions) {
      if (ReferenceEquals(instruction, store) || instruction is IrBr)
        continue;
      if (instruction is not (IrLoad { IsDeviceRead: false } or IrGep
          or IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc }
          or IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl
            or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor }))
        return null;
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, body) && !ReferenceEquals(user, counter)))
        return null;
    }
    if (ByteAddress(store.Pointer, counter, start, last) is not { Stride: 2 or 3 or 4 } destination)
      return null;

    // Integer promotion/truncation does not affect the low byte of these modular operations.
    var value = StripByteCasts(store.Value);
    var loads = body.Instructions.OfType<IrLoad>().ToList();
    if (InvertedByte(value) is { } inverted && loads is [var only] && ReferenceEquals(only, inverted)
        && ByteAddress(inverted.Pointer, counter, start, last) == destination)
      return new($"rt_interleaved8_invert{destination.Stride}", new(destination.Base, destination.First));

    if (destination.Stride != 2 || value is not IrBinary operation
        || StripByteCasts(operation.Lhs) is not IrLoad left || StripByteCasts(operation.Rhs) is not IrLoad right
        || loads.Count != 2 || ReferenceEquals(left, right) || !loads.Contains(left) || !loads.Contains(right)
        || left.Type is not { IsInteger: true, Bits: 8 } || right.Type is not { IsInteger: true, Bits: 8 }
        || ByteAddress(left.Pointer, counter, start, last) != destination
        || ByteAddress(right.Pointer, counter, start, last) is not { Stride: 2 } other
        || !ReferenceEquals(other.Base, destination.Base) || Math.Abs(other.First - destination.First) != 1)
      return null;
    var suffix = operation.Op switch {
      IrBinaryOp.Add => "add",
      IrBinaryOp.Sub => "sub",
      IrBinaryOp.And => "and",
      IrBinaryOp.Or => "or",
      IrBinaryOp.Xor => "xor",
      _ => null,
    };
    if (suffix is null)
      return null;
    var channel = destination.First < other.First ? 0 : 1;
    return new($"rt_interleaved8_pair{channel}_{suffix}", new(destination.Base, Math.Min(destination.First, other.First)));
  }

  private static IrValue StripByteCasts(IrValue value) {
    while (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast
        && cast.Type is { IsInteger: true, Bits: >= 8 } && cast.Value.Type is { IsInteger: true, Bits: >= 8 })
      value = cast.Value;
    return value;
  }

  private static IrLoad? InvertedByte(IrValue value) {
    if (value is not IrBinary operation)
      return null;
    var left = StripByteCasts(operation.Lhs);
    var right = StripByteCasts(operation.Rhs);
    static bool IsMask(IrValue v) => v is IrConstantInt c && (c.Value & 255) == 255;
    IrValue? load = operation.Op switch {
      IrBinaryOp.Sub when IsMask(left) => right,
      IrBinaryOp.Xor when IsMask(left) => right,
      IrBinaryOp.Xor when IsMask(right) => left,
      _ => null,
    };
    return load is IrLoad { Type: { IsInteger: true, Bits: 8 } } byteLoad ? byteLoad : null;
  }

  private static StridedByte? ByteAddress(IrValue pointer, IrPhi counter, long start, long last) {
    long firstOffset = 0, lastOffset = 0;
    while (pointer is IrGep { ElementType: null } gep) {
      if (AffineRange(gep.ByteOffset, counter, start, last) is not { } offset)
        return null;
      firstOffset += offset.First;
      lastOffset += offset.Last;
      pointer = gep.BasePtr;
    }
    var bytes = pointer switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 8 } } alloca => alloca.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 8 } } global => global.Count,
      _ => 0,
    };
    if (pointer.Type.IsFarPointer || firstOffset < 0 || lastOffset < firstOffset || lastOffset >= bytes
        || lastOffset > ushort.MaxValue)
      return null;
    var delta = lastOffset - firstOffset;
    var intervals = last - start;
    if (intervals <= 0 || delta % intervals != 0)
      return null;
    return new(pointer, firstOffset, delta / intervals, lastOffset, bytes);
  }

  // Endpoints are sufficient only for proven affine expressions. Reject any operation that could wrap
  // at an intermediate width; sampling three iterations would miss a wrap later in the loop.
  private static (long First, long Last)? AffineRange(IrValue value, IrPhi counter, long start, long last) {
    if (ReferenceEquals(value, counter))
      return (start, last);
    if (value.Type is not { IsInteger: true, Bits: >= 1 and <= 32 })
      return null;
    if (value is IrConstantInt constant)
      return Fits(value.Type, constant.Value, constant.Value) ? (constant.Value, constant.Value) : null;
    if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast) {
      if (AffineRange(cast.Value, counter, start, last) is not { } range
          || cast.Op == IrCastOp.ZExt && Math.Min(range.First, range.Last) < 0
          || cast.Op == IrCastOp.SExt && Math.Max(range.First, range.Last) >= (1L << (cast.Value.Type.Bits - 1)))
        return null;
      return Fits(value.Type, range.First, range.Last) ? range : null;
    }
    if (value is not IrBinary binary || AffineRange(binary.Lhs, counter, start, last) is not { } l
        || AffineRange(binary.Rhs, counter, start, last) is not { } r)
      return null;
    try {
      (long First, long Last)? result = binary.Op switch {
        IrBinaryOp.Add => (checked(l.First + r.First), checked(l.Last + r.Last)),
        IrBinaryOp.Sub => (checked(l.First - r.First), checked(l.Last - r.Last)),
        IrBinaryOp.Mul when l.First == l.Last || r.First == r.Last
          => (checked(l.First * r.First), checked(l.Last * r.Last)),
        IrBinaryOp.Shl when r.First == r.Last && r.First >= 0 && r.First < value.Type.Bits
          => (checked(l.First * (1L << (int)r.First)), checked(l.Last * (1L << (int)r.First))),
        _ => null,
      };
      return result is { } endpoints && Fits(value.Type, endpoints.First, endpoints.Last) ? endpoints : null;
    } catch (OverflowException) {
      return null;
    }
  }

  private static bool Fits(IrType type, long first, long last) {
    var min = type.Signed ? -(1L << (type.Bits - 1)) : 0;
    var max = (1L << (type.Signed ? type.Bits - 1 : type.Bits)) - 1;
    return Math.Min(first, last) >= min && Math.Max(first, last) <= max;
  }
}
