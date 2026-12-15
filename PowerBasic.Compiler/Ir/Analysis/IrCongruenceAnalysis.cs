namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Demand-driven congruence queries for constant remainder folding (O0223).
/// A null residue means unknown. Machine arithmetic preserves a residue only if it cannot
/// wrap or the requested modulus divides the wrap period. No cyclic SSA fixpoint is needed.
/// </summary>
internal sealed class IrCongruenceAnalysis(IrRangeAnalysis ranges) {

  private const int _MAX_DEPTH = 10;

  internal IrConstantInt? FoldRemainder(IrBinary remainder) {
    var type = remainder.Type;
    if (!Supported(type) || remainder.Parent is not { } block
        || remainder.Rhs is not IrConstantInt divisor || divisor.Type != type
        || type.Signed != (remainder.Op == IrBinaryOp.SRem))
      return null;

    var d = Constant(divisor);
    // Signed MIN / -1 may trap on a target; do not remove that operation.
    if (d is 0 or -1 or long.MinValue)
      return null;
    var modulus = Math.Abs(d);
    if (this.Residue(remainder.Lhs, modulus, block, _MAX_DEPTH) is not { } residue)
      return null;
    if (residue == 0 || !type.Signed)
      return new IrConstantInt(type, residue);

    var range = this.Range(remainder.Lhs, block);
    if (range.IsEmpty)
      return null;
    // Signed remainder truncates toward zero, unlike the canonical congruence residue.
    return range.Lo >= 0 ? new IrConstantInt(type, residue)
      : range.Hi <= 0 ? new IrConstantInt(type, residue - modulus) : null;
  }

  private long? Residue(IrValue value, long modulus, IrBasicBlock block, int depth) {
    if (!Supported(value.Type) || depth <= 0)
      return null;
    if (modulus == 1)
      return 0;
    if (value is IrConstantInt constant)
      return Normalize(Constant(constant), modulus);
    if (value is IrCast cast && Supported(cast.Value.Type))
      return this.CastResidue(cast, modulus, block, depth);
    if (value is not IrBinary binary || binary.Rhs.Type != binary.Type
        || binary.Op is not (IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul))
      return null;
    if (!WrapPreserves(binary.Type, modulus) && !this.IsExact(binary, block))
      return null;

    if (binary.Op == IrBinaryOp.Mul) {
      if (binary.Rhs is IrConstantInt right)
        return this.MultiplyResidue(binary.Lhs, Constant(right), modulus, block, depth);
      if (binary.Lhs is IrConstantInt left)
        return this.MultiplyResidue(binary.Rhs, Constant(left), modulus, block, depth);
    }

    var l = this.Residue(binary.Lhs, modulus, block, depth - 1);
    var r = this.Residue(binary.Rhs, modulus, block, depth - 1);
    if (binary.Op == IrBinaryOp.Mul && (l == 0 || r == 0))
      return 0;
    if (l is not { } a || r is not { } b)
      return null;
    return Normalize(binary.Op switch {
      IrBinaryOp.Add => (Int128)a + b,
      IrBinaryOp.Sub => (Int128)a - b,
      _ => (Int128)a * b,
    }, modulus);
  }

  private long? MultiplyResidue(IrValue value, long factor, long modulus, IrBasicBlock block, int depth) {
    var reducedFactor = Normalize(factor, modulus);
    if (reducedFactor == 0)
      return 0;
    // k*x modulo m only needs x modulo m/gcd(k,m).
    var reducedModulus = modulus / Gcd(reducedFactor, modulus);
    return this.Residue(value, reducedModulus, block, depth - 1) is { } residue
      ? Normalize((Int128)reducedFactor * residue, modulus) : null;
  }

  private long? CastResidue(IrCast cast, long modulus, IrBasicBlock block, int depth) {
    var source = cast.Value.Type;
    var target = cast.Type;
    var range = this.Range(cast.Value, block);
    var preserves = cast.Op switch {
      IrCastOp.Trunc => Fits(range, target) || WrapPreserves(target, modulus),
      IrCastOp.SExt => source.Signed && target.Signed || WrapPreserves(source, modulus),
      IrCastOp.ZExt => !source.Signed && Fits(range, target)
        || source.Signed && range.Lo >= 0 && Fits(range, target)
        || WrapPreserves(source, modulus),
      _ => false,
    };
    return preserves ? this.Residue(cast.Value, modulus, block, depth - 1) : null;
  }

  private bool IsExact(IrBinary binary, IrBasicBlock block) {
    var l = this.Range(binary.Lhs, block);
    var r = this.Range(binary.Rhs, block);
    var mathematical = binary.Op switch {
      IrBinaryOp.Add => l.Add(r),
      IrBinaryOp.Sub => l.Subtract(r),
      _ => l.Multiply(r),
    };
    return Fits(mathematical, binary.Type);
  }

  private ValueRange Range(IrValue value, IrBasicBlock block)
    => value is IrConstantInt c ? ValueRange.Of(Constant(c)) : ranges.RangeAt(value, block);

  private static bool Supported(IrType type)
    => type.IsInteger && type.Bits is > 1 and <= 64 && (type.Signed || type.Bits < 64);

  private static bool Fits(ValueRange range, IrType type)
    => !range.IsEmpty && !range.IsTop && range.Lo >= ValueRange.OfType(type).Lo
      && range.Hi <= ValueRange.OfType(type).Hi;

  private static bool WrapPreserves(IrType type, long modulus)
    => ((Int128)1 << type.Bits) % modulus == 0;

  private static long Constant(IrConstantInt value)
    => value.Type.Signed ? IrConstFold.Wrap(value.Value, value.Type) : (long)value.ZeroExtended;

  private static long Normalize(Int128 value, long modulus) {
    var residue = (long)(value % modulus);
    return residue < 0 ? residue + modulus : residue;
  }

  private static long Gcd(long a, long b) {
    while (b != 0)
      (a, b) = (b, a % b);
    return a;
  }
}
