using System.Numerics;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>A byte address relative to a common invariant root, expressed in iteration ordinals.</summary>
internal readonly record struct IrNestedAffineAddress(long[] Strides, long Constant, int Bytes);

/// <summary>Conservative direction-vector queries for rectangular counted-loop nests of any rank.</summary>
internal static class IrNestedLoopDependenceAnalysis {
  private const int _MAX_EXACT_STEPS = 4096;

  /// <summary>Whether interchanging adjacent dimensions may reverse any conflicting iteration pair.</summary>
  public static bool MayReverseAdjacent(
      IrNestedAffineAddress first, IrNestedAffineAddress second, long[] trips, int axis) {
    var directions = new IrDependenceDirection?[trips.Length];
    for (var i = 0; i < axis; ++i)
      directions[i] = IrDependenceDirection.Equal;
    directions[axis] = IrDependenceDirection.Less;
    directions[axis + 1] = IrDependenceDirection.Greater;
    if (MayOverlap(first, second, trips, directions))
      return true;
    directions[axis] = IrDependenceDirection.Greater;
    directions[axis + 1] = IrDependenceDirection.Less;
    return MayOverlap(first, second, trips, directions);
  }

  /// <summary>
  /// Whether this vector can contain overlapping byte ranges. Null components are unrestricted;
  /// false proves disjointness. True can denote either a solution or an unresolved equation.
  /// </summary>
  public static bool MayOverlap(
      IrNestedAffineAddress first, IrNestedAffineAddress second, long[] trips,
      IrDependenceDirection?[] directions) {
    // A - B must be in [1 - width(A), width(B) - 1] for the half-open byte ranges to overlap.
    var constant = (BigInteger)first.Constant - second.Constant;
    var low = 1 - (BigInteger)first.Bytes - constant;
    var high = (BigInteger)second.Bytes - 1 - constant;
    var deltas = new (long Min, long Max)[trips.Length];
    BigInteger minimum = 0, maximum = 0, gcd = 0;
    for (var i = 0; i < trips.Length; ++i) {
      deltas[i] = DeltaBounds(trips[i], directions[i]);
      if (deltas[i].Min > deltas[i].Max)
        return false;
      var range = AxisBounds(first.Strides[i], second.Strides[i], trips[i], directions[i]);
      minimum += range.Min;
      maximum += range.Max;
      gcd = directions[i] == IrDependenceDirection.Equal
        ? BigInteger.GreatestCommonDivisor(gcd, (BigInteger)first.Strides[i] - second.Strides[i])
        : BigInteger.GreatestCommonDivisor(BigInteger.GreatestCommonDivisor(gcd, first.Strides[i]), second.Strides[i]);
    }
    if (minimum > high || maximum < low || !ContainsMultiple(low, high, gcd))
      return false;
    if (!first.Strides.AsSpan().SequenceEqual(second.Strides))
      return true;

    // Equal coefficients reduce the two iteration ordinals to their difference in every dimension.
    // Every integer delta in the direction-constrained box is attainable.
    return MayOverlapEqualStrides(first.Strides, deltas, low, high);
  }

  private static (long Min, long Max) DeltaBounds(long trips, IrDependenceDirection? direction) => direction switch {
    IrDependenceDirection.Less => (1, trips - 1),
    IrDependenceDirection.Greater => (1 - trips, -1),
    IrDependenceDirection.Equal => (0, 0),
    _ => (1 - trips, trips - 1),
  };

  private static (BigInteger Min, BigInteger Max) AxisBounds(
      long firstStride, long secondStride, long trips, IrDependenceDirection? direction) {
    BigInteger a = firstStride, b = secondStride, last = trips - 1;
    if (direction is null) {
      var x = a * last;
      var y = -b * last;
      return (BigInteger.Min(0, x) + BigInteger.Min(0, y), BigInteger.Max(0, x) + BigInteger.Max(0, y));
    }

    // A linear function over the ordered pair of ordinals reaches its extrema at the
    // vertices of the triangle (or the diagonal for equality).
    if (direction == IrDependenceDirection.Equal) {
      var end = (a - b) * last;
      return (BigInteger.Min(0, end), BigInteger.Max(0, end));
    }
    if (direction == IrDependenceDirection.Greater)
      (a, b) = (-b, -a);
    var first = -b;
    var second = -b * last;
    var third = a * (last - 1) - b * last;
    return (BigInteger.Min(first, BigInteger.Min(second, third)),
      BigInteger.Max(first, BigInteger.Max(second, third)));
  }

  private static bool MayOverlapEqualStrides(
      long[] strides, (long Min, long Max)[] deltas, BigInteger low, BigInteger high) {
    // Solve the widest delta dimension arithmetically, enumerate the others only within a fixed budget.
    var solved = 0;
    for (var i = 1; i < deltas.Length; ++i)
      if (deltas[i].Max - deltas[i].Min > deltas[solved].Max - deltas[solved].Min)
        solved = i;
    long combinations = 1;
    for (var i = 0; i < deltas.Length; ++i) {
      if (i == solved)
        continue;
      var count = deltas[i].Max - deltas[i].Min + 1;
      if (count > _MAX_EXACT_STEPS / combinations)
        return true;
      combinations *= count;
    }

    var coefficient = -(BigInteger)strides[solved];
    var min = BigInteger.Min(coefficient * deltas[solved].Min, coefficient * deltas[solved].Max);
    var max = BigInteger.Max(coefficient * deltas[solved].Min, coefficient * deltas[solved].Max);
    for (long combination = 0; combination < combinations; ++combination) {
      var ordinal = combination;
      BigInteger offset = 0;
      for (var i = 0; i < deltas.Length; ++i) {
        if (i == solved)
          continue;
        var count = deltas[i].Max - deltas[i].Min + 1;
        var delta = deltas[i].Min + ordinal % count;
        ordinal /= count;
        offset -= (BigInteger)strides[i] * delta;
      }
      if (ContainsMultiple(BigInteger.Max(min, low - offset), BigInteger.Min(max, high - offset),
          BigInteger.Abs(coefficient)))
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
