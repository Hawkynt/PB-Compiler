using System.Numerics;
using PowerBasic.Compiler.Numerics;

namespace PowerBasic.Compiler.Ir.Passes;

internal static partial class IrCompileTimeEvaluator {

  internal static bool SupportedFloat(IrType type)
    => type.IsIeeeFloat && type.Bits is 32 or 64 or 80;

  private static bool SupportedFloatCast(IrCast cast) => cast.Op switch {
    IrCastOp.SIToFP or IrCastOp.UIToFP => SupportedInteger(cast.Value.Type) && SupportedFloat(cast.Type),
    IrCastOp.FPExt or IrCastOp.FPTrunc => SupportedFloat(cast.Value.Type) && SupportedFloat(cast.Type),
    IrCastOp.FPToSI or IrCastOp.FPToUI or IrCastOp.FPToSIRound or IrCastOp.FPToUIRound
      => SupportedFloat(cast.Value.Type) && SupportedInteger(cast.Type),
    _ => false,
  };

  // Floating SSA values carry the binary64 pattern, never a rounded approximation of F80.
  // Exclude denormals and negative zero to avoid target FP environment and signed-zero differences.
  private static bool TryEncodeFloat(IrType type, double number, out long result) {
    result = BitConverter.DoubleToInt64Bits(number);
    if (!SupportedFloat(type) || !double.IsFinite(number) || result == long.MinValue
        || number != 0 && !double.IsNormal(number))
      return false;
    return type.Bits != 32 || (double)(float)number == number && (number == 0 || float.IsNormal((float)number));
  }

  // Directed rounding bounds the exact result. The exact-only policy requires equal bounds;
  // the LLVM policy additionally accepts bounds that round to the same declared-width pattern.
  private static bool TryFloatBinary(IrBinary binary, long left, long right, out long result, bool roundedIeee) {
    result = 0;
    var l = Extended80.FromDouble(BitConverter.Int64BitsToDouble(left));
    var r = Extended80.FromDouble(BitConverter.Int64BitsToDouble(right));
    if (binary.Op == IrBinaryOp.FDiv && r.IsZero)
      return false;
    var low = EvaluateFloat(binary.Op, l, r, FloatRounding.Down);
    var high = EvaluateFloat(binary.Op, l, r, FloatRounding.Up);
    if (!low.IsFinite || !high.IsFinite || low.IsZero || high.IsZero)
      return false;
    if (roundedIeee && binary.Type.Bits is 32 or 64) {
      // The exact result lies between the directed bounds. Nearest-even rounding is monotone;
      // agreement at the destination width proves the answer without a double-rounding assumption.
      var lower = binary.Type.Bits == 32 ? (double)low.ToSingle() : low.ToDouble();
      var upper = binary.Type.Bits == 32 ? (double)high.ToSingle() : high.ToDouble();
      return BitConverter.DoubleToInt64Bits(lower) == BitConverter.DoubleToInt64Bits(upper)
        && TryEncodeFloat(binary.Type, lower, out result);
    }
    if (!low.Equals(high))
      return false;
    var number = low.ToDouble();
    return low.Equals(Extended80.FromDouble(number)) && TryEncodeFloat(binary.Type, number, out result);
  }

  private static Extended80 EvaluateFloat(IrBinaryOp op, Extended80 left, Extended80 right, FloatRounding mode)
    => op switch {
      IrBinaryOp.FAdd => Extended80.Add(left, right, mode),
      IrBinaryOp.FSub => Extended80.Subtract(left, right, mode),
      IrBinaryOp.FMul => Extended80.Multiply(left, right, mode),
      IrBinaryOp.FDiv => Extended80.Divide(left, right, mode),
      _ => Extended80.NaN,
    };

  private static bool TryFloatCompare(IrCmpPred predicate, long left, long right, out long result) {
    var l = BitConverter.Int64BitsToDouble(left);
    var r = BitConverter.Int64BitsToDouble(right);
    result = predicate switch {
      IrCmpPred.Foeq => l == r ? 1 : 0,
      IrCmpPred.Fone => l != r ? 1 : 0,
      IrCmpPred.Folt => l < r ? 1 : 0,
      IrCmpPred.Fole => l <= r ? 1 : 0,
      IrCmpPred.Fogt => l > r ? 1 : 0,
      IrCmpPred.Foge => l >= r ? 1 : 0,
      _ => -1,
    };
    return result >= 0;
  }

  internal static bool TryFloatCast(IrCastOp op, IrType from, IrType to, long value, out long result) {
    result = 0;
    if (op is IrCastOp.SIToFP or IrCastOp.UIToFP) {
      if (!SupportedInteger(from) || !SupportedFloat(to))
        return false;
      var integer = op == IrCastOp.SIToFP ? new BigInteger(Signed(from.Bits, value))
        : new BigInteger(Unsigned(from.Bits, value));
      var number = (double)integer;
      return new BigInteger(number) == integer && TryEncodeFloat(to, number, out result);
    }

    if (!SupportedFloat(from))
      return false;
    var source = BitConverter.Int64BitsToDouble(value);
    if (op is IrCastOp.FPExt or IrCastOp.FPTrunc)
      return TryEncodeFloat(to, source, out result);

    if (!SupportedInteger(to) || !double.IsFinite(source) || source != Math.Truncate(source)
        || op is not (IrCastOp.FPToSI or IrCastOp.FPToSIRound or IrCastOp.FPToUI or IrCastOp.FPToUIRound))
      return false;
    var signed = op is IrCastOp.FPToSI or IrCastOp.FPToSIRound;
    var bits = signed ? to.Bits - 1 : to.Bits;
    var limit = BigInteger.One << bits;
    var exact = new BigInteger(source);
    if (exact < (signed ? -limit : BigInteger.Zero) || exact >= limit)
      return false;
    result = exact.Sign < 0 ? Wrap(to, (long)exact) : Wrap(to, unchecked((long)(ulong)exact));
    return true;
  }
}
