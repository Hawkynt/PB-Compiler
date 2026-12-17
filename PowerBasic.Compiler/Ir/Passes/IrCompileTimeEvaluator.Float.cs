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

  // Discover a bounded, single-source expression in postorder. Integer calculations remain
  // outside the expression: the actual SSA integer value is the table index.
  internal static bool TryFloatingInput(IrValue root, out IrValue source, out IrInstruction[] expression) {
    IrValue? integerSource = null;
    var seen = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    var instructions = new List<IrInstruction>();
    var success = Visit(root) && integerSource is not null;
    source = integerSource!;
    expression = instructions.ToArray();
    return success;

    bool Visit(IrValue value) {
      if (!seen.Add(value))
        return true;
      if (seen.Count > 64 || !SupportedFloat(value.Type))
        return false;
      switch (value) {
        case IrConstantFloat constant:
          return TryEncodeConstant(constant, out _);
        case IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP } cast
            when SupportedInteger(cast.Value.Type):
          if (cast.Value is not IrConstantInt) {
            if (integerSource is not null && !ReferenceEquals(integerSource, cast.Value))
              return false;
            integerSource = cast.Value;
          }
          break;
        case IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } cast when Visit(cast.Value):
          break;
        case IrBinary binary when binary.IsFloatOp && Visit(binary.Lhs) && Visit(binary.Rhs):
          break;
        case IrFNeg neg when Visit(neg.Value):
          break;
        default:
          return false;
      }
      instructions.Add((IrInstruction)value);
      return true;
    }
  }

  internal static bool TryEvaluateFloatingInput(IrValue source, IrInstruction[] expression, Int128 input,
      bool roundedIeee, bool nativeX87, out Int128 result) {
    result = 0;
    var values = new Dictionary<IrValue, Int128>(ReferenceEqualityComparer.Instance) {
      [source] = Wrap(source.Type, input),
    };
    foreach (var instruction in expression) {
      switch (instruction) {
        case IrCast cast when TryCast(cast, values, out result, roundedIeee, nativeX87):
          break;
        case IrBinary binary when TryBinary(binary, values, out result, roundedIeee, nativeX87):
          break;
        case IrFNeg neg when ValueOf(neg.Value, values, out var operand)
                            && TryNegateFloat(neg.Type, operand, out result):
          break;
        default:
          return false;
      }
      values[instruction] = result;
    }
    return expression.Length > 0;
  }

  // Binary32/64 values keep their exactly widened binary64 pattern. Binary80 uses the full
  // architectural fields, packed into an Int128 independently of the compiler host's byte order.
  internal static IrFloat80 ExtendedBits(Int128 value)
    => new(unchecked((ushort)(value >> 64)), unchecked((ulong)value));

  private static Extended80 DecodeFloat(IrType type, Int128 value) {
    if (type.Bits != 80)
      return Extended80.FromDouble(BitConverter.Int64BitsToDouble(unchecked((long)value)));
    var bits = ExtendedBits(value);
    return Extended80.FromBits(bits.SignExponent, bits.Significand);
  }

  private static bool TryEncodeFloat(IrType type, double number, out Int128 result) {
    result = BitConverter.DoubleToInt64Bits(number);
    if (!SupportedFloat(type) || type.Bits == 80 || !double.IsFinite(number) || result == long.MinValue
        || number != 0 && !double.IsNormal(number))
      return false;
    return type.Bits != 32 || (double)(float)number == number && (number == 0 || float.IsNormal((float)number));
  }

  private static bool TryEncodeExtended(Extended80 value, out Int128 result) {
    var (signExponent, significand) = value.GetBits();
    var bits = new IrFloat80(signExponent, significand);
    result = ((Int128)signExponent << 64) | significand;
    return bits.IsFinite && (bits.Exponent != 0 || bits.IsZero && !bits.Sign);
  }

  private static bool TryEncodeConstant(IrConstantFloat constant, out Int128 result) {
    if (constant.Type.Bits == 80 && constant.Type.IsIeeeFloat) {
      var bits = constant.Float80;
      return TryEncodeExtended(Extended80.FromBits(bits.SignExponent, bits.Significand), out result);
    }
    result = 0;
    return constant.TryGetDoubleExact(out var number) && TryEncodeFloat(constant.Type, number, out result);
  }

  private static bool TryEncodeExact(IrType type, Extended80 value, out Int128 result) {
    if (type.Bits == 80)
      return TryEncodeExtended(value, out result);
    result = 0;
    var number = value.ToDouble();
    return value.Equals(Extended80.FromDouble(number)) && TryEncodeFloat(type, number, out result);
  }

  private static bool TryEncodeConversion(IrType type, Extended80 value, out Int128 result, bool roundedIeee) {
    if (!roundedIeee || type.Bits == 80)
      return TryEncodeExact(type, value, out result);
    return TryEncodeFloat(type, type.Bits == 32 ? (double)value.ToSingle() : value.ToDouble(), out result);
  }

  private static bool TryNegateFloat(IrType type, Int128 operand, out Int128 result)
    => TryEncodeExact(type, Extended80.Negate(DecodeFloat(type, operand)), out result);

  private static bool TryFloatBinary(IrBinary binary, Int128 left, Int128 right, out Int128 result, bool roundedIeee, bool nativeX87) {
    result = 0;
    var l = DecodeFloat(binary.Lhs.Type, left);
    var r = DecodeFloat(binary.Rhs.Type, right);
    if (binary.Op == IrBinaryOp.FDiv && r.IsZero)
      return false;
    if (nativeX87) {
      // The x87 computes at extended precision, then the selector stores at the declared width.
      var rounded = EvaluateFloat(binary.Op, l, r, FloatRounding.ToNearestEven);
      return rounded.IsFinite && !rounded.IsZero && TryEncodeConversion(binary.Type, rounded, out result, true);
    }
    if (roundedIeee && binary.Type.Bits == 80) {
      var rounded = EvaluateFloat(binary.Op, l, r, FloatRounding.ToNearestEven);
      return rounded.IsFinite && !rounded.IsZero && TryEncodeExtended(rounded, out result);
    }
    var low = EvaluateFloat(binary.Op, l, r, FloatRounding.Down);
    var high = EvaluateFloat(binary.Op, l, r, FloatRounding.Up);
    if (!low.IsFinite || !high.IsFinite || low.IsZero || high.IsZero)
      return false;
    if (roundedIeee && binary.Type.Bits is 32 or 64) {
      // Nearest-even rounding is monotone. Equal rounded bounds prove correct rounding at the
      // declared width without assuming double rounding through binary80 is harmless.
      var lower = binary.Type.Bits == 32 ? (double)low.ToSingle() : low.ToDouble();
      var upper = binary.Type.Bits == 32 ? (double)high.ToSingle() : high.ToDouble();
      return BitConverter.DoubleToInt64Bits(lower) == BitConverter.DoubleToInt64Bits(upper)
        && TryEncodeFloat(binary.Type, lower, out result);
    }
    return low.Equals(high) && TryEncodeExact(binary.Type, low, out result);
  }

  private static Extended80 EvaluateFloat(IrBinaryOp op, Extended80 left, Extended80 right, FloatRounding mode)
    => op switch {
      IrBinaryOp.FAdd => Extended80.Add(left, right, mode),
      IrBinaryOp.FSub => Extended80.Subtract(left, right, mode),
      IrBinaryOp.FMul => Extended80.Multiply(left, right, mode),
      IrBinaryOp.FDiv => Extended80.Divide(left, right, mode),
      _ => Extended80.NaN,
    };

  private static bool TryFloatCompare(IrCmp compare, Int128 left, Int128 right, out Int128 result) {
    result = 0;
    if (Extended80.Compare(DecodeFloat(compare.Lhs.Type, left), DecodeFloat(compare.Rhs.Type, right)) is not { } order)
      return false;
    result = compare.Pred switch {
      IrCmpPred.Foeq => order == 0 ? 1 : 0,
      IrCmpPred.Fone => order != 0 ? 1 : 0,
      IrCmpPred.Folt => order < 0 ? 1 : 0,
      IrCmpPred.Fole => order <= 0 ? 1 : 0,
      IrCmpPred.Fogt => order > 0 ? 1 : 0,
      IrCmpPred.Foge => order >= 0 ? 1 : 0,
      _ => -1,
    };
    return result >= 0;
  }

  internal static bool TryFloatCast(IrCastOp op, IrType from, IrType to, Int128 value, out Int128 result, bool roundedIeee = false, bool nativeX87 = false) {
    result = 0;
    if (nativeX87 && op is IrCastOp.FPToMbf or IrCastOp.MbfToFP)
      return TryMbfCast(op, from, to, value, out result);
    if (op is IrCastOp.SIToFP or IrCastOp.UIToFP) {
      if (!SupportedInteger(from) || !SupportedFloat(to))
        return false;
      var integer = unchecked((long)value);
      var signed = op == IrCastOp.SIToFP;
      Extended80 exact;
      if (signed)
        exact = Extended80.FromInt64(Signed(from.Bits, integer));
      else {
        var magnitude = Unsigned(from.Bits, integer);
        if (magnitude == 0)
          exact = Extended80.Zero;
        else {
          var shift = BitOperations.LeadingZeroCount(magnitude);
          exact = Extended80.FromBits((ushort)(16383 + 63 - shift), magnitude << shift);
        }
      }
      return TryEncodeConversion(to, exact, out result, roundedIeee);
    }

    if (!SupportedFloat(from))
      return false;
    var source = DecodeFloat(from, value);
    if (op is IrCastOp.FPExt or IrCastOp.FPTrunc)
      return TryEncodeConversion(to, source, out result, roundedIeee || nativeX87);

    if (!SupportedInteger(to)
        || op is not (IrCastOp.FPToSI or IrCastOp.FPToSIRound or IrCastOp.FPToUI or IrCastOp.FPToUIRound))
      return false;
    var (signExponent, significand) = source.GetBits();
    var exponent = signExponent & 0x7fff;
    var scale = exponent - 16383 - 63;
    BigInteger integerValue = significand;
    if (scale >= 0)
      integerValue <<= scale;
    else {
      var shifted = integerValue >> -scale;
      var remainder = integerValue - (shifted << -scale);
      if (!remainder.IsZero) {
        if (!roundedIeee && !nativeX87)
          return false;
        if (op is IrCastOp.FPToSIRound or IrCastOp.FPToUIRound) {
          var half = BigInteger.One << (-scale - 1);
          if (remainder > half || remainder == half && !shifted.IsEven)
            ++shifted;
        }
      }
      integerValue = shifted;
    }
    if ((signExponent & 0x8000) != 0)
      integerValue = -integerValue;
    var signedResult = op is IrCastOp.FPToSI or IrCastOp.FPToSIRound;
    var limit = BigInteger.One << (signedResult ? to.Bits - 1 : to.Bits);
    if (integerValue < (signedResult ? -limit : BigInteger.Zero) || integerValue >= limit)
      return false;
    result = Wrap(to, integerValue.Sign < 0 ? (long)integerValue : unchecked((long)(ulong)integerValue));
    return true;
  }
}
