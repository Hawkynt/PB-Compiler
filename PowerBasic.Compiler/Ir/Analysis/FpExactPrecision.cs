using System.Numerics;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>O0347: sufficient zero-error proof for a dyadic expression at a demanded precision.</summary>
internal sealed class FpExactPrecision(IrType narrow, IrRangeAnalysis? ranges, IrBasicBlock block) {

  // Every value is an integer multiple of 2^Exponent, with coefficient magnitude at most Magnitude.
  private readonly record struct Bound(BigInteger Magnitude, int Exponent) {
    public bool Fits(IrType type) {
      if (!type.IsIeeeFloat)
        return false;
      if (this.Magnitude.IsZero)
        return true;
      var (precision, minExponent, maxExponent) = type.Bits switch {
        32 => (24, -149, 127),
        64 => (53, -1074, 1023),
        80 => (64, -16445, 16383),
        _ => (0, 0, 0),
      };
      return precision != 0 && this.Magnitude <= (BigInteger.One << precision)
        && this.Exponent >= minExponent
        && this.Exponent + this.Magnitude.GetBitLength() - 1 <= maxExponent;
    }
  }

  private readonly Dictionary<IrValue, Bound?> _memo = new(ReferenceEqualityComparer.Instance);

  public bool CanRepresent(IrValue value) => this.Prove(value, 0) is not null;

  private Bound? Prove(IrValue value, int depth) {
    if (depth >= 64)
      return null;
    if (this._memo.TryGetValue(value, out var cached))
      return cached;
    // Seed before descending so an unexpected cyclic expression cannot recurse indefinitely.
    this._memo[value] = null;
    var candidate = value switch {
      IrConstantFloat constant => Constant(constant),
      IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP } cast => this.Integer(cast),
      IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } cast => this.Prove(cast.Value, depth + 1),
      IrBinary binary => this.Binary(binary, depth + 1),
      _ => null,
    };
    return this._memo[value] = candidate is { } fact && fact.Fits(value.Type) && fact.Fits(narrow)
      ? fact : null;
  }

  private Bound? Integer(IrCast cast) {
    var source = cast.Value;
    var bits = source.Type.Bits;
    if (!source.Type.IsInteger || bits is < 1 or > 64)
      return null;

    var signed = cast.Op == IrCastOp.SIToFP;
    if (source is IrConstantInt constant) {
      var raw = new BigInteger(constant.ZeroExtended);
      if (signed && raw >= (BigInteger.One << (bits - 1)))
        raw -= BigInteger.One << bits;
      return new(BigInteger.Abs(raw), 0);
    }

    // Range analysis uses the type's signedness, whereas the cast uses the opcode's.
    // In particular, never interpret an unsigned range crossing the sign bit as signed.
    if (bits > 1 && signed == source.Type.Signed && ranges?.RangeAt(source, block) is { } range
        && !range.IsTop && !range.IsEmpty)
      return new(BigInteger.Max(BigInteger.Abs(range.Lo), BigInteger.Abs(range.Hi)), 0);

    var magnitude = signed ? BigInteger.One << (bits - 1) : (BigInteger.One << bits) - 1;
    return new(magnitude, 0);
  }

  private static Bound? Constant(IrConstantFloat constant) {
    if (!constant.Type.IsIeeeFloat || !constant.TryGetDoubleExact(out var value) || !double.IsFinite(value))
      return null;
    if (constant.Type.Bits == 80 && !constant.Float80.IsCanonical)
      return null;
    var bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(value));
    var encodedExponent = (int)((bits >> 52) & 0x7ff);
    var coefficient = bits & ((1UL << 52) - 1);
    if (encodedExponent != 0)
      coefficient |= 1UL << 52;
    if (coefficient == 0)
      return new(BigInteger.Zero, 0);
    var trailing = BitOperations.TrailingZeroCount(coefficient);
    var exponent = (encodedExponent == 0 ? -1074 : encodedExponent - 1075) + trailing;
    return new(new BigInteger(coefficient >> trailing), exponent);
  }

  private Bound? Binary(IrBinary binary, int depth) {
    if (this.Prove(binary.Lhs, depth) is not { } left || this.Prove(binary.Rhs, depth) is not { } right)
      return null;
    return binary.Op switch {
      IrBinaryOp.FAdd or IrBinaryOp.FSub => Add(left, right),
      IrBinaryOp.FMul => new(left.Magnitude * right.Magnitude, left.Exponent + right.Exponent),
      // A coefficient bound of one alone does not prove a nonzero divisor.
      IrBinaryOp.FDiv when binary.Rhs is IrConstantFloat && right.Magnitude.IsOne
        => new(left.Magnitude, left.Exponent - right.Exponent),
      _ => null,
    };
  }

  private static Bound Add(Bound left, Bound right) {
    if (left.Magnitude.IsZero)
      return right;
    if (right.Magnitude.IsZero)
      return left;
    var exponent = Math.Min(left.Exponent, right.Exponent);
    return new((left.Magnitude << (left.Exponent - exponent))
      + (right.Magnitude << (right.Exponent - exponent)), exponent);
  }
}
