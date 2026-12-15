using System.Numerics;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>A byte address relative to a common invariant root, expressed in iteration ordinals.</summary>
internal readonly record struct IrNestedAffineAddress(long OuterStride, long InnerStride, long Constant, int Bytes);

/// <summary>Conservative direction vectors for two rectangular counted-loop dimensions.</summary>
internal static class IrNestedLoopDependenceAnalysis {
  private const int _MAX_EXACT_STEPS = 4096;

  /// <summary>Whether this direction can contain overlapping byte ranges. False is a proof of disjointness.</summary>
  public static bool MayOverlap(
      IrNestedAffineAddress first, IrNestedAffineAddress second, long outerTrips, long innerTrips,
      IrDependenceDirection outerDirection, IrDependenceDirection innerDirection) {
    var outer = DeltaBounds(outerTrips, outerDirection);
    var inner = DeltaBounds(innerTrips, innerDirection);
    if (outer.Min > outer.Max || inner.Min > inner.Max)
      return false;

    // A - B must be in [1 - width(A), width(B) - 1] for the half-open byte ranges to overlap.
    var constant = (BigInteger)first.Constant - second.Constant;
    var low = 1 - (BigInteger)first.Bytes - constant;
    var high = (BigInteger)second.Bytes - 1 - constant;

    var outerRange = AxisBounds(first.OuterStride, second.OuterStride, outerTrips, outerDirection);
    var innerRange = AxisBounds(first.InnerStride, second.InnerStride, innerTrips, innerDirection);
    if (outerRange.Min + innerRange.Min > high || outerRange.Max + innerRange.Max < low)
      return false;

    if (first.OuterStride != second.OuterStride || first.InnerStride != second.InnerStride)
      return true;

    // With equal coefficients the two iteration ordinals reduce to their difference. Every
    // integer delta in the direction-constrained rectangle is attainable.
    return MayOverlapEqualStrides(- (BigInteger)first.OuterStride, outer,
      - (BigInteger)first.InnerStride, inner, low, high);
  }

  private static (long Min, long Max) DeltaBounds(long trips, IrDependenceDirection direction) => direction switch {
    IrDependenceDirection.Less => (1, trips - 1),
    IrDependenceDirection.Greater => (1 - trips, -1),
    _ => (0, 0),
  };

  private static (BigInteger Min, BigInteger Max) AxisBounds(
      long firstStride, long secondStride, long trips, IrDependenceDirection direction) {
    BigInteger a = firstStride, b = secondStride, last = trips - 1;
    // A linear function over the ordered pair of ordinals reaches its extrema at the
    // vertices of the triangle (or the diagonal for equality).
    if (direction == IrDependenceDirection.Equal) {
      var end = (a - b) * last;
      return (BigInteger.Min(0, end), BigInteger.Max(0, end));
    }

    if (direction == IrDependenceDirection.Greater) {
      (a, b) = (-b, -a);
    }
    var x = -b;
    var y = -b * last;
    var z = a * (last - 1) - b * last;
    return (BigInteger.Min(x, BigInteger.Min(y, z)), BigInteger.Max(x, BigInteger.Max(y, z)));
  }

  private static bool MayOverlapEqualStrides(
      BigInteger a, (long Min, long Max) outer, BigInteger b, (long Min, long Max) inner,
      BigInteger low, BigInteger high) {
    if (outer.Max - outer.Min > inner.Max - inner.Min) {
      (outer, inner) = (inner, outer);
      (a, b) = (b, a);
    }

    var gcd = BigInteger.GreatestCommonDivisor(a, b);
    if (!ContainsMultiple(low, high, gcd))
      return false;
    if (outer.Max - outer.Min >= _MAX_EXACT_STEPS)
      return true; // bounded compile-time work; an unresolved direction remains possible

    var min = BigInteger.Min(b * inner.Min, b * inner.Max);
    var max = BigInteger.Max(b * inner.Min, b * inner.Max);
    for (var delta = outer.Min; delta <= outer.Max; ++delta) {
      var offset = a * delta;
      if (ContainsMultiple(BigInteger.Max(min, low - offset), BigInteger.Min(max, high - offset),
          BigInteger.Abs(b)))
        return true;
    }
    return false;
  }

  private static bool ContainsMultiple(BigInteger low, BigInteger high, BigInteger factor) {
    if (low > high)
      return false;
    if (factor.IsZero)
      return low <= 0 && high >= 0;
    var remainder = (low % factor + factor) % factor;
    return low + (factor - remainder) % factor <= high;
  }
}
