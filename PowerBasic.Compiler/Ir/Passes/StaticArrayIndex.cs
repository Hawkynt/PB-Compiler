namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Recognizes the element-indexed and widened byte-offset forms of static integer array access.</summary>
internal static class StaticArrayIndex {

  public static bool Matches(IrGep address, IrPhi counter, IrType element, int delta,
      HashSet<IrInstruction> work) {
    if (address.ElementType is { } typed)
      return typed.SameStorage(element) && MatchIndex(address.ByteOffset, counter, delta, work);
    if (element is not { IsInteger: true, Bits: 8 or 16 } || !counter.Type.Equals(IrType.I16))
      return false;
    var offset = address.ByteOffset;
    if (element.Bits == 8)
      return MatchIndex(offset, counter, delta, work);
    // BASIC lowering widens a subscript to LONG before scaling it. Require a wide byte offset:
    // a signed word offset could wrap above 16383 even though the element index fits.
    if (!offset.Type.Equals(IrType.I32) || offset is not IrBinary scale)
      return false;
    if (!(scale.Op == IrBinaryOp.Mul && scale.Rhs is IrConstantInt { Value: 2 }
          || scale.Op == IrBinaryOp.Shl && scale.Rhs is IrConstantInt { Value: 1 }))
      return false;
    if (!MatchIndex(scale.Lhs, counter, delta, work))
      return false;
    work.Add(scale);
    return true;
  }

  private static bool MatchIndex(IrValue value, IrPhi counter, int delta, HashSet<IrInstruction> work) {
    if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt, Type.Bits: 32 } cast
        && cast.Value.Type.Equals(IrType.I16)) {
      if (!MatchIndex(cast.Value, counter, delta, work))
        return false;
      work.Add(cast);
      return true;
    }
    if (delta == 0)
      return ReferenceEquals(value, counter);
    if (value is not IrBinary { Rhs: IrConstantInt constant } add
        || !(add.Op == IrBinaryOp.Add && constant.Value == delta
          || add.Op == IrBinaryOp.Sub && constant.Value == -delta)
        || !MatchIndex(add.Lhs, counter, 0, work))
      return false;
    work.Add(add);
    return true;
  }
}
