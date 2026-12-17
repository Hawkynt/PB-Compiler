using System.Numerics;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>First failing header test of a fixed-width additive integer recurrence.</summary>
public static class IrTripCount {
  /// <summary>A proven trip-count expression over invariant SSA operands.</summary>
  public abstract record Result;

  public sealed record Constant(long Count) : Result;

  /// <summary>The widened, clamped directional quotient; valid for the ranges proved at the loop entry.</summary>
  public sealed record Symbolic(IrValue Start, IrValue Bound, IrValue Step, IrCmpPred Predicate) : Result {
    public long? Evaluate(long start, long bound, long step)
      => Calculate(this.Start.Type, start, bound, step, this.Predicate);
  }

  /// <summary>
  /// Returns zero for an initially false predicate, or null for a cycle without an exit, unsupported
  /// type/predicate, or a count outside Int64. The increment is modular even for a signed comparison.
  /// </summary>
  public static long? Calculate(IrType type, long start, long bound, long step, IrCmpPred predicate) {
    ArgumentNullException.ThrowIfNull(type);
    if (!type.IsInteger || type.Bits is not (8 or 16 or 32 or 64))
      return null;

    var modulus = BigInteger.One << type.Bits;
    var mask = modulus - 1;
    var x = (BigInteger)start & mask;
    var limit = (BigInteger)bound & mask;
    var delta = (BigInteger)step & mask;
    if (predicate is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge) {
      // Rotating the sign bit maps two's-complement order to an ordinary unsigned interval.
      x ^= modulus >> 1;
      limit ^= modulus >> 1;
    }

    var max = modulus - 1;
    return predicate switch {
      IrCmpPred.Slt or IrCmpPred.Ult => FirstHit(modulus, x, delta, limit, max),
      IrCmpPred.Sle or IrCmpPred.Ule => FirstHit(modulus, x, delta, limit + 1, max),
      IrCmpPred.Sgt or IrCmpPred.Ugt => FirstHit(modulus, x, delta, 0, limit),
      IrCmpPred.Sge or IrCmpPred.Uge => FirstHit(modulus, x, delta, 0, limit - 1),
      IrCmpPred.Ne => FirstHit(modulus, x, delta, limit, limit),
      IrCmpPred.Eq => x != limit ? 0L : delta.IsZero ? null : 1L,
      _ => null,
    };
  }

  private static long? FirstHit(BigInteger modulus, BigInteger x, BigInteger delta,
      BigInteger lo, BigInteger hi) {
    if (lo > hi)
      return null;
    if (x >= lo && x <= hi)
      return 0;
    if (delta.IsZero)
      return null;

    // Most FOR loops reach the interval without wrapping. The first directional quotient
    // is exact if its landing point is in the interval; otherwise use the modular proof.
    var signedStep = delta <= modulus / 2 ? delta : delta - modulus;
    var distance = signedStep.Sign > 0 ? lo - x : x - hi;
    if (distance.Sign > 0) {
      var stride = BigInteger.Abs(signedStep);
      var candidate = (distance + stride - 1) / stride;
      var landing = x + candidate * signedStep;
      if (landing >= lo && landing <= hi)
        return candidate <= long.MaxValue ? (long)candidate : null;
    }

    var period = modulus / BigInteger.GreatestCommonDivisor(modulus, delta);
    var high = BigInteger.Min(period, (BigInteger)long.MaxValue + 1);
    if (!HasHit(high, modulus, x, delta, lo, hi))
      return null;
    var low = BigInteger.One;
    while (low < high) {
      var middle = (low + high) / 2;
      if (HasHit(middle, modulus, x, delta, lo, hi))
        high = middle;
      else
        low = middle + 1;
    }
    return (long)(low - 1);
  }

  private static bool HasHit(BigInteger count, BigInteger modulus, BigInteger x,
      BigInteger delta, BigInteger lo, BigInteger hi)
    => FloorSum(count, modulus, delta, x + modulus - lo)
       > FloorSum(count, modulus, delta, x + modulus - hi - 1);

  // Sum floor((a*k+b)/m) for 0 <= k < n. Remove integral parts, then count
  // the remaining lattice points by rows instead of columns (Euclidean descent).
  private static BigInteger FloorSum(BigInteger n, BigInteger m, BigInteger a, BigInteger b) {
    var whole = n * (n - 1) / 2 * (a / m) + n * (b / m);
    a %= m;
    b %= m;
    var height = (a * (n - 1) + b) / m;
    if (height.IsZero)
      return whole;
    return whole + n * height - FloorSum(height, a, m, m - b + a - 1);
  }
}
