using System.Numerics;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Pure evaluation of an instruction whose operands are all constants. Integer ops
/// honour the result type's bit width (two's-complement wrap) and the opcode's
/// signedness; operations whose result would be undefined (division by zero,
/// INT_MIN/-1, out-of-range shifts or float-to-int) are declined (return null) so the
/// runtime semantics — including traps — are never silently altered.
/// </summary>
public static class IrConstFold {

  /// <summary>Folds an instruction to a constant, or returns null if it cannot or must not be folded.</summary>
  public static IrConstant? TryFold(IrInstruction inst) => inst switch {
    IrFNeg { Value: IrConstantFloat value } neg when value.Type.Equals(neg.Type) => NegateFloat(value),
    IrBinary b => FoldBinary(b),
    IrCmp c => FoldCmp(c),
    IrCast cast => FoldCast(cast),
    _ => null,
  };

  /// <summary>Sign-extends a raw value from a type's bit width into a canonical long.</summary>
  public static long Wrap(long value, IrType type) {
    if (type.Bits >= 64)
      return value;
    var mask = (1L << type.Bits) - 1;
    var masked = value & mask;
    var signBit = 1L << (type.Bits - 1);
    return (masked ^ signBit) - signBit;
  }

  private static ulong Unsigned(IrConstantInt c) => c.ZeroExtended;

  private static IrConstantFloat? NegateFloat(IrConstantFloat value) => value.Type.Bits switch {
    32 => new(value.Type, BitConverter.Int32BitsToSingle(
      BitConverter.SingleToInt32Bits((float)value.Value) ^ int.MinValue)),
    64 => new(value.Type, BitConverter.Int64BitsToDouble(
      BitConverter.DoubleToInt64Bits(value.Value) ^ long.MinValue)),
    80 => IrConstantFloat.FromFloat80Bits(
      (ushort)(value.Float80.SignExponent ^ 0x8000), value.Float80.Significand),
    _ => null,
  };

  private static BigInteger Signed(BigInteger bits, int width)
    => (bits & (BigInteger.One << (width - 1))) == 0 ? bits : bits - (BigInteger.One << width);

  private static IrConstantWideInt? FoldWideBinary(IrBinary b, IrConstantWideInt l, IrConstantWideInt r) {
    if (!b.Type.SameStorage(l.Type) || !b.Type.SameStorage(r.Type))
      return null;
    var a = l.BitPattern;
    var c = r.BitPattern;
    var width = b.Type.Bits;
    var sa = Signed(a, width);
    var sc = Signed(c, width);
    // Keep the existing folder's refusal contract for undefined division and shifts.
    var validSignedDivisor = !sc.IsZero && !(sa == -(BigInteger.One << (width - 1)) && sc == -1);
    BigInteger? result = b.Op switch {
      IrBinaryOp.Add => a + c,
      IrBinaryOp.Sub => a - c,
      IrBinaryOp.Mul => a * c,
      IrBinaryOp.And => a & c,
      IrBinaryOp.Or => a | c,
      IrBinaryOp.Xor => a ^ c,
      IrBinaryOp.UDiv when !c.IsZero => a / c,
      IrBinaryOp.URem when !c.IsZero => a % c,
      IrBinaryOp.SDiv when validSignedDivisor => sa / sc,
      IrBinaryOp.SRem when validSignedDivisor => sa % sc,
      IrBinaryOp.Shl when c < width => a << (int)c,
      IrBinaryOp.LShr when c < width => a >> (int)c,
      IrBinaryOp.AShr when c < width => sa >> (int)c,
      _ => null,
    };
    return result is { } bits ? new IrConstantWideInt(b.Type, bits) : null;
  }

  private static IrConstant? FoldBinary(IrBinary b) {
    if (b.Lhs is IrConstantWideInt wideLeft && b.Rhs is IrConstantWideInt wideRight)
      return FoldWideBinary(b, wideLeft, wideRight);
    if (b.Type.IsVector || b.Type.IsInteger && b.Type.Bits > 64)
      return null;
    if (b.Lhs is IrConstantFloat fl && b.Rhs is IrConstantFloat fr)
      return fl.TryGetDoubleExact(out var left) && fr.TryGetDoubleExact(out var right)
        ? FoldFloat(b, left, right)
        : null;
    if (b.Lhs is not IrConstantInt l || b.Rhs is not IrConstantInt r)
      return null;

    var t = b.Type;
    long s;
    switch (b.Op) {
      case IrBinaryOp.Add: s = l.Value + r.Value; break;
      case IrBinaryOp.Sub: s = l.Value - r.Value; break;
      case IrBinaryOp.Mul: s = l.Value * r.Value; break;
      case IrBinaryOp.And: s = l.Value & r.Value; break;
      case IrBinaryOp.Or: s = l.Value | r.Value; break;
      case IrBinaryOp.Xor: s = l.Value ^ r.Value; break;
      case IrBinaryOp.SDiv or IrBinaryOp.SRem: {
        var dividend = Wrap(l.Value, t);
        var divisor = Wrap(r.Value, t);
        if (divisor == 0)
          return null;
        var minimum = t.Bits >= 64 ? long.MinValue : -(1L << (t.Bits - 1));
        if (dividend == minimum && divisor == -1) {
          // Word IDIV may fault even when only the remainder is used. The software
          // LONG/QUAD remainder instead returns zero without a quotient overflow.
          if (b.Op == IrBinaryOp.SRem && t.Bits is 32 or 64)
            return new IrConstantInt(t, 0);
          return null;
        }
        s = b.Op == IrBinaryOp.SDiv ? dividend / divisor : dividend % divisor;
        break;
      }
      case IrBinaryOp.UDiv:
        if (Unsigned(r) == 0)
          return null;
        s = (long)(Unsigned(l) / Unsigned(r));
        break;
      case IrBinaryOp.URem:
        if (Unsigned(r) == 0)
          return null;
        s = (long)(Unsigned(l) % Unsigned(r));
        break;
      case IrBinaryOp.Shl:
        if (r.Value < 0 || r.Value >= t.Bits)
          return null;
        s = l.Value << (int)r.Value;
        break;
      case IrBinaryOp.LShr:
        if (r.Value < 0 || r.Value >= t.Bits)
          return null;
        s = (long)(Unsigned(l) >> (int)r.Value);
        break;
      case IrBinaryOp.AShr:
        if (r.Value < 0 || r.Value >= t.Bits)
          return null;
        s = Wrap(l.Value, t) >> (int)r.Value;
        break;
      default:
        return null;
    }
    return new IrConstantInt(t, Wrap(s, t));
  }

  /// <summary>
  /// Constant float arithmetic - folded ONLY when the result is exact.
  ///
  /// The target computes on the x87 at EIGHTY bits; this folds in a 64-bit double. When the true
  /// result is representable in a double the two agree exactly, and folding is free. When it is not,
  /// they differ in the last bit - and that difference is observable: PB hands a float to the
  /// formatter at the x87's own width, so <c>$COMPAT tb10</c>, whose formatter prints seventeen
  /// significant digits, showed <c>2 / 3</c> as .6666666666666666 folded against the hardware's
  /// .6666666666666667. Six programs of the differential battery turned on it.
  ///
  /// Exactness is TESTED rather than guessed at. A fused multiply-add computes its product without
  /// an intermediate rounding, so it recovers the error term a plain operation threw away: the
  /// product is exact when <c>fma(l, r, -p)</c> is zero, and the quotient when <c>fma(q, r, -l)</c>
  /// is. Addition uses the classic two-sum, whose error term is exact whenever no overflow occurs.
  /// Refusing to fold costs an instruction; folding wrongly costs a digit nobody can trace.
  ///
  /// Arbitrary F80 operands reach this method only when each is exactly representable as binary64.
  /// Wider-exponent or extra-significand-bit constants are deliberately left to the target instead of
  /// being rounded into the host evaluator.
  /// </summary>
  private static IrConstant? FoldFloat(IrBinary b, double l, double r) {
    double value;
    switch (b.Op) {
      case IrBinaryOp.FAdd:
      case IrBinaryOp.FSub: {
        var addend = b.Op == IrBinaryOp.FAdd ? r : -r;
        value = l + addend;
        if (!double.IsFinite(value))
          return null;
        // two-sum: the part of the exact sum the rounding dropped
        var back = value - l;
        if ((l - (value - back)) + (addend - back) != 0.0)
          return null;
        break;
      }
      case IrBinaryOp.FMul:
        value = l * r;
        if (!double.IsFinite(value) || Math.FusedMultiplyAdd(l, r, -value) != 0.0)
          return null;
        break;
      case IrBinaryOp.FDiv:
        if (r == 0.0)
          return null;                               // leave x/0 to the runtime (PB error 11)
        value = l / r;
        if (!double.IsFinite(value) || Math.FusedMultiplyAdd(value, r, -l) != 0.0)
          return null;
        break;
      default:
        return null;
    }
    return new IrConstantFloat(b.Type, NarrowFloat(value, b.Type));
  }

  private static IrConstant? FoldCmp(IrCmp c) {
    if (c.Lhs is IrConstantWideInt wl && c.Rhs is IrConstantWideInt wr && wl.Type.SameStorage(wr.Type)) {
      var a = wl.BitPattern;
      var b = wr.BitPattern;
      var sa = Signed(a, wl.Type.Bits);
      var sb = Signed(b, wr.Type.Bits);
      bool? result = c.Pred switch {
        IrCmpPred.Eq => a == b,
        IrCmpPred.Ne => a != b,
        IrCmpPred.Slt => sa < sb,
        IrCmpPred.Sle => sa <= sb,
        IrCmpPred.Sgt => sa > sb,
        IrCmpPred.Sge => sa >= sb,
        IrCmpPred.Ult => a < b,
        IrCmpPred.Ule => a <= b,
        IrCmpPred.Ugt => a > b,
        IrCmpPred.Uge => a >= b,
        _ => null,
      };
      return result is { } truth ? IrBuilder.ConstBool(truth) : null;
    }
    if (c.Lhs.Type.IsVector || c.Rhs.Type.IsVector || c.Lhs.Type.Bits > 80 || c.Rhs.Type.Bits > 80)
      return null;
    if (c.Lhs is IrConstantInt li && c.Rhs is IrConstantInt ri) {
      long a = Wrap(li.Value, li.Type), bb = Wrap(ri.Value, ri.Type);
      ulong ua = li.ZeroExtended, ub = ri.ZeroExtended;
      var result = c.Pred switch {
        IrCmpPred.Eq => a == bb,
        IrCmpPred.Ne => a != bb,
        IrCmpPred.Slt => a < bb,
        IrCmpPred.Sle => a <= bb,
        IrCmpPred.Sgt => a > bb,
        IrCmpPred.Sge => a >= bb,
        IrCmpPred.Ult => ua < ub,
        IrCmpPred.Ule => ua <= ub,
        IrCmpPred.Ugt => ua > ub,
        IrCmpPred.Uge => ua >= ub,
        _ => (bool?)null,
      };
      return result is { } b ? new IrConstantInt(IrType.I1, b ? 1 : 0) : null;
    }
    if (c.Lhs is IrConstantFloat lf && c.Rhs is IrConstantFloat rf
        && lf.TryGetDoubleExact(out var left) && rf.TryGetDoubleExact(out var right)) {
      var result = c.Pred switch {
        IrCmpPred.Foeq => left == right,
        IrCmpPred.Fone => left != right,
        IrCmpPred.Folt => left < right,
        IrCmpPred.Fole => left <= right,
        IrCmpPred.Fogt => left > right,
        IrCmpPred.Foge => left >= right,
        _ => (bool?)null,
      };
      return result is { } b ? new IrConstantInt(IrType.I1, b ? 1 : 0) : null;
    }
    return null;
  }

  private static IrConstant? FoldCast(IrCast cast) {
    var to = cast.Type;
    var from = cast.Value.Type;
    if (from.IsVector || to.IsVector)
      return null;
    if (from.IsInteger && from.Bits > 64 || to.IsInteger && to.Bits > 64)
      return FoldWideCast(cast);
    switch (cast.Op) {
      case IrCastOp.Trunc when cast.Value is IrConstantInt c:
        return new IrConstantInt(to, Wrap(c.Value, to));
      case IrCastOp.ZExt when cast.Value is IrConstantInt c:
        return new IrConstantInt(to, Wrap((long)c.ZeroExtended, to));
      case IrCastOp.SExt when cast.Value is IrConstantInt c:
        // sign-extend from the SOURCE width before wrapping to the target. An i1 constant holds its
        // raw 1, so folding straight to the target gave 1 where BASIC's TRUE is -1 - and every
        // comparison the optimizer could decide at compile time went out as 1 on all three back ends
        return new IrConstantInt(to, Wrap(Wrap(c.Value, cast.Value.Type), to));
      // An integer into EXT is exact, as FILD is: through a double it lost every bit past the 53rd.
      case IrCastOp.SIToFP when cast.Value is IrConstantInt c && IsExtended(to):
        return new IrConstantFloat(IrFloat80.FromInt64(Wrap(c.Value, cast.Value.Type)));
      case IrCastOp.UIToFP when cast.Value is IrConstantInt c && IsExtended(to):
        return new IrConstantFloat(IrFloat80.FromUInt64(c.ZeroExtended));
      case IrCastOp.SIToFP when cast.Value is IrConstantInt c:
        return new IrConstantFloat(to, NarrowFloat(Wrap(c.Value, cast.Value.Type), to));
      case IrCastOp.UIToFP when cast.Value is IrConstantInt c:
        return new IrConstantFloat(to, NarrowFloat(c.ZeroExtended, to));
      case IrCastOp.FPExt or IrCastOp.FPTrunc when cast.Value is IrConstantFloat c
          && c.TryGetDoubleExact(out var sourceFloat):
        return new IrConstantFloat(to, NarrowFloat(sourceFloat, to));
      case IrCastOp.FPToSI when cast.Value is IrConstantFloat c
          && c.TryGetDoubleExact(out var truncating) && InLongRange(truncating):
        return new IrConstantInt(to, Wrap((long)truncating, to));
      // the rounding conversion folds by the same rule the hardware applies: nearest, ties to even
      case IrCastOp.FPToSIRound when cast.Value is IrConstantFloat c
          && c.TryGetDoubleExact(out var rounding) && InLongRange(rounding):
        return new IrConstantInt(to, Wrap((long)Math.Round(rounding, MidpointRounding.ToEven), to));
      // FPToUIRound is deliberately NOT folded here, and neither was FPToUI before it. Folding it is
      // correct arithmetic and would be an improvement, but it removes the cast that currently stops
      // IrBasicWriter rendering DIFF05, DIFF58 and DIFF61 - and rendering those three exposes a
      // separate, undiagnosed gap in how the writer materializes UNSIGNED arithmetic into declared
      // pb35 variables (a WORD that wraps, a DWORD compared against a signed operand). The fold
      // belongs with the fix for that, not ahead of it.
      // bitcast reinterprets the bit pattern between same-width int and float
      case IrCastOp.BitCast when cast.Value is IrConstantFloat cf && to.IsInteger && to.Bits == 32
          && cf.TryGetDoubleExact(out var f32):
        return new IrConstantInt(to, BitConverter.SingleToInt32Bits((float)f32));
      case IrCastOp.BitCast when cast.Value is IrConstantFloat cf && to.IsInteger && to.Bits == 64
          && cf.TryGetDoubleExact(out var f64):
        return new IrConstantInt(to, BitConverter.DoubleToInt64Bits(f64));
      case IrCastOp.BitCast when cast.Value is IrConstantInt ci && to.IsFloat && to.Bits == 32:
        return new IrConstantFloat(to, BitConverter.Int32BitsToSingle((int)ci.Value));
      case IrCastOp.BitCast when cast.Value is IrConstantInt ci && to.IsFloat && to.Bits == 64:
        return new IrConstantFloat(to, BitConverter.Int64BitsToDouble(ci.Value));
      default:
        return null;
    }
  }

  private static IrConstant? FoldWideCast(IrCast cast) {
    var from = cast.Value.Type;
    var to = cast.Type;
    if (!from.IsInteger || !to.IsInteger || from.Bits <= 0 || to.Bits <= 0
        || to.Bits > 64 && to.Bits is not (128 or 256 or 512))
      return null;
    BigInteger? bits = cast.Value switch {
      IrConstantWideInt wide => wide.BitPattern,
      IrConstantInt narrow when from.Bits <= 64 => new BigInteger(narrow.ZeroExtended),
      _ => null,
    };
    if (bits is not { } value)
      return null;
    switch (cast.Op) {
      case IrCastOp.SExt when from.Bits < to.Bits:
        value = Signed(value, from.Bits);
        break;
      case IrCastOp.ZExt when from.Bits < to.Bits:
      case IrCastOp.Trunc when from.Bits > to.Bits:
      case IrCastOp.BitCast when from.Bits == to.Bits:
        break;
      default:
        return null;
    }
    if (to.Bits > 64)
      return new IrConstantWideInt(to, value);
    var low = (ulong)(value & ((BigInteger.One << to.Bits) - 1));
    return new IrConstantInt(to, Wrap(unchecked((long)low), to));
  }

  private static double NarrowFloat(double value, IrType type) => type.Bits == 32 ? (float)value : value;
  private static bool IsExtended(IrType type) => type is { Kind: IrTypeKind.Float, Format: IrFloatFormat.Ieee, Bits: 80 };
  private static bool InLongRange(double v) => v is >= -9.2e18 and <= 9.2e18 && !double.IsNaN(v);
}
