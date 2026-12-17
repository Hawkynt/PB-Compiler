namespace PowerBasic.Compiler.Ir.Passes;

public static partial class PackedLoopVectorization {
  private static Loop? MatchBytes(IrBasicBlock preheader, IrBasicBlock body,
      IrBasicBlock exit, IrPhi counter, IrCmp compare, IrCondBr branch, IrBinary next,
      long start, long trip, long exitValue) {
    if (body.Instructions.OfType<IrStore>().ToList() is not [{ Value.Type: { IsInteger: true, Bits: 8 } } store]
        || store.IsPackedMode13Write || compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;
    var operation = store.Value is IrCast { Op: IrCastOp.Trunc, Value: IrBinary narrowed }
      ? narrowed : store.Value as IrBinary;
    // Float demotion may compute the sum in SINGLE and widen it again before the rounding store;
    // these small integers are exact in every IEEE format, so the widening casts change nothing.
    var floating = store.Value is IrCast { Op: IrCastOp.FPToUIRound or IrCastOp.FPToSIRound } rounding
      && WithoutFloatWidening(rounding.Value) is IrBinary { Op: IrBinaryOp.FAdd or IrBinaryOp.FSub } sum
      && sum.Type.IsIeeeFloat && sum.Type.Bits >= 32;
    if (floating)
      operation = (IrBinary)WithoutFloatWidening(((IrCast)store.Value).Value);
    if (operation is null || !floating && (!operation.Type.IsInteger || operation.Type.Bits < 8))
      return null;
    // PB promotes byte +/- to floating point before rounding into byte storage.
    // The two converted byte values and their sum/difference are exact (at most
    // 510 in magnitude), including negative results. The native rounding store
    // keeps the low byte, which is exactly the modular lane operation.
    var left = floating ? FloatByteLoad(operation.Lhs) : ByteLoad(operation.Lhs);
    var right = floating ? FloatByteLoad(operation.Rhs) : ByteLoad(operation.Rhs);
    if (left is null)
      return null;
    var kernel = operation.Op switch {
      IrBinaryOp.FAdd when floating && right is not null => "rt_packed8_add",
      IrBinaryOp.FSub when floating && right is not null => "rt_packed8_sub",
      IrBinaryOp.Add when right is not null => "rt_packed8_add",
      IrBinaryOp.Sub when right is not null => "rt_packed8_sub",
      IrBinaryOp.And when right is not null => "rt_packed8_and",
      IrBinaryOp.Or when right is not null => "rt_packed8_or",
      IrBinaryOp.Xor when right is not null => "rt_packed8_xor",
      IrBinaryOp.Xor when operation.Rhs is IrConstantInt constant && (constant.ZeroExtended & 255) == 255
        => "rt_packed8_not",
      _ => null,
    };
    if (kernel is null)
      return null;
    right ??= left; // unary NOT has the same calling convention; its third pointer is unused
    if (ByteElementAt(store.Pointer, counter, start, trip, body) is not { } c
        || ByteElementAt(left.Pointer, counter, start, trip, body) is not { } a
        || ByteElementAt(right.Pointer, counter, start, trip, body) is not { } b
        || HasShiftedOverlap(c, a, trip) || HasShiftedOverlap(c, b, trip))
      return null;

    // Every removed instruction must be part of the proven expression or counter increment.
    // In particular, do not erase an unrelated trapping computation or a device observation.
    var used = new HashSet<IrInstruction>();
    CollectBodyDependencies(store, body, used);
    CollectBodyDependencies(next, body, used);
    foreach (var instruction in body.Instructions) {
      if (instruction is IrBr)
        continue;
      if (!used.Contains(instruction) || instruction is IrLoad load && load != left && load != right
          || instruction.Users.Any(user => user.Parent != body && user != counter))
        return null;
    }
    return new(preheader, [body], exit, counter, trip, exitValue, kernel, c, a, b,
      null, start, compare.Pred == IrCmpPred.Sle);
  }

  private static IrValue WithoutFloatWidening(IrValue value) {
    while (value is IrCast { Op: IrCastOp.FPExt, Type.IsIeeeFloat: true, Value.Type.IsIeeeFloat: true } widening)
      value = widening.Value;
    return value;
  }

  private static IrLoad? FloatByteLoad(IrValue value)
    => value is IrCast {
      Op: IrCastOp.SIToFP or IrCastOp.UIToFP,
      Type: { IsIeeeFloat: true, Bits: >= 32 },
      Value: { Type: { IsInteger: true, Bits: 8 } } integer,
    } ? ByteLoad(integer) : null;

  private static IrLoad? ByteLoad(IrValue value) {
    while (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast
        && cast.Type.IsInteger && cast.Type.Bits >= 8)
      value = cast.Value;
    return value is IrLoad { Type: { IsInteger: true, Bits: 8 }, IsDeviceRead: false } load ? load : null;
  }

  private static void CollectBodyDependencies(IrValue value, IrBasicBlock body, HashSet<IrInstruction> used) {
    if (value is not IrInstruction instruction || instruction.Parent != body || !used.Add(instruction))
      return;
    foreach (var operand in instruction.Operands)
      CollectBodyDependencies(operand, body, used);
  }

  private static bool HasShiftedOverlap(Element destination, Element source, long trip)
    => ReferenceEquals(destination.Base, source.Base) && destination.Offset != source.Offset
      && Math.Abs(destination.Offset - source.Offset) < trip;

  private static Element? ByteElementAt(IrValue pointer, IrPhi counter, long start, long trip, IrBasicBlock body) {
    if (pointer is not IrGep gep || gep.BasePtr.Type.IsFarPointer
        || gep.ElementType is { } elementType && (!elementType.IsInteger || elementType.Bits != 8))
      return null;
    var count = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 8 } } slot when slot.Parent != body => slot.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 8 }, Bytes: null } global => global.Count,
      _ => 0,
    };
    if (count <= 0 || count > ushort.MaxValue)
      return null;
    try {
      if (ByteAffineRange(gep.ByteOffset, counter, start, start + trip - 1) is not { } range
          || range.First < 0 || range.Last >= count || range.Last - range.First != trip - 1)
        return null;
      return new(gep.BasePtr, range.First);
    } catch (OverflowException) {
      return null;
    }
  }

  // Endpoints suffice only for affine expressions whose intermediate values cannot wrap.
  // Unlike sampling three adjacent iterations, this proves every address in the loop.
  private static (long First, long Last)? ByteAffineRange(IrValue value, IrPhi counter, long start, long last) {
    if (!value.Type.IsInteger || value.Type.Bits is < 8 or > 32)
      return null;
    (long First, long Last)? result;
    if (ReferenceEquals(value, counter))
      result = (start, last);
    else if (value is IrConstantInt constant) {
      var number = value.Type.IsUnsigned ? (long)constant.ZeroExtended : IrConstFold.Wrap(constant.Value, value.Type);
      result = (number, number);
    } else if (value is IrCast cast && ByteAffineRange(cast.Value, counter, start, last) is { } input) {
      result = cast.Op switch {
        IrCastOp.SExt when FitsRange(input, cast.Value.Type.Bits, signed: true) => input,
        IrCastOp.ZExt when Math.Min(input.First, input.Last) >= 0 => input,
        IrCastOp.Trunc => input,
        _ => null,
      };
    } else if (value is IrBinary binary
        && ByteAffineRange(binary.Lhs, counter, start, last) is { } a
        && ByteAffineRange(binary.Rhs, counter, start, last) is { } b) {
      result = checked(binary.Op switch {
        IrBinaryOp.Add => (a.First + b.First, a.Last + b.Last),
        IrBinaryOp.Sub => (a.First - b.First, a.Last - b.Last),
        IrBinaryOp.Mul when a.First == a.Last || b.First == b.Last => (a.First * b.First, a.Last * b.Last),
        IrBinaryOp.Shl when b.First == b.Last && b.First >= 0 && b.First < value.Type.Bits
          => (a.First * (1L << (int)b.First), a.Last * (1L << (int)b.First)),
        _ => ((long First, long Last)?)null,
      });
    } else
      return null;
    return result is { } range && FitsRange(range, value.Type.Bits, value.Type.Signed) ? range : null;
  }

  private static bool FitsRange((long First, long Last) range, int bits, bool signed) {
    var limit = 1L << (signed ? bits - 1 : bits);
    return Math.Min(range.First, range.Last) >= (signed ? -limit : 0)
      && Math.Max(range.First, range.Last) < limit;
  }
}
