using System.Numerics;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>Bounded integer equations over iteration ordinals, independent of IR and target layout.</summary>
internal static class IrAffineDependenceSolver {
  private const int _MAX_DISTANCES = 65536;
  private const int _MAX_SEARCH = 4096;

  private readonly record struct Solutions(
    BigInteger Difference, BigInteger Step, BigInteger First, BigInteger Last);

  /// <summary>All distinct distances for a non-constant one-dimensional address pair.</summary>
  public static HashSet<long>? FindDistances(
      long a, long b, long firstConstant, long secondConstant, int firstBytes, int secondBytes, long trips) {
    var distances = new HashSet<long>();
    var offset = (BigInteger)secondConstant - firstConstant;
    for (long byteDelta = 1L - firstBytes; byteDelta < secondBytes; ++byteDelta) {
      if (Solve(a, b, offset + byteDelta, trips, 1 - trips, trips - 1) is not { } solutions)
        continue;
      if (solutions.Step.IsZero) {
        distances.Add((long)solutions.Difference);
        continue;
      }
      if (solutions.Last - solutions.First >= _MAX_DISTANCES)
        return null;
      for (var t = solutions.First; t <= solutions.Last; ++t) {
        distances.Add((long)(solutions.Difference + solutions.Step * t));
        if (distances.Count > _MAX_DISTANCES)
          return null;
      }
    }
    return distances;
  }

  /// <summary>True for a witness, false for a proof of disjointness, null if the search budget is exhausted.</summary>
  public static bool? Test(long[] first, long[] second, long firstConstant, long secondConstant,
      int firstBytes, int secondBytes, long[] trips, IrDependenceDirection[] directions) {
    var ranges = new (long Min, long Max)[trips.Length];
    var axes = new (BigInteger Min, BigInteger Max)[trips.Length];
    BigInteger minimum = 0, maximum = 0, gcd = 0;
    var solved = 0;
    for (var i = 0; i < trips.Length; ++i) {
      var last = trips[i] - 1;
      ranges[i] = directions[i] switch {
        IrDependenceDirection.Less => (1, last),
        IrDependenceDirection.Greater => (-last, -1),
        _ => (0, 0),
      };
      if (ranges[i].Min > ranges[i].Max)
        return false;
      axes[i] = Bounds(first[i], second[i], last, directions[i]);
      minimum += axes[i].Min;
      maximum += axes[i].Max;
      gcd = ranges[i].Min == 0 && ranges[i].Max == 0
        ? BigInteger.GreatestCommonDivisor(gcd, (BigInteger)first[i] - second[i])
        : BigInteger.GreatestCommonDivisor(BigInteger.GreatestCommonDivisor(gcd, first[i]), second[i]);
      if (Work(first[i], second[i], trips[i], directions[i]) >
          Work(first[solved], second[solved], trips[solved], directions[solved]))
        solved = i;
    }

    var offset = (BigInteger)secondConstant - firstConstant;
    var low = BigInteger.Max(minimum, offset + 1 - firstBytes);
    var high = BigInteger.Min(maximum, offset + secondBytes - 1);
    if (!ContainsMultiple(low, high, gcd))
      return false;

    // Keep the most expensive axis for the exact two-variable equation; enumerate only the others.
    var budget = _MAX_SEARCH;
    return Search(0, 0, minimum, maximum);

    bool? Search(int axis, BigInteger sum, BigInteger remainingMin, BigInteger remainingMax) {
      if (--budget < 0)
        return null;
      if (sum + remainingMax < low || sum + remainingMin > high)
        return false;
      if (axis == trips.Length) {
        var min = BigInteger.Max(low - sum, axes[solved].Min);
        var max = BigInteger.Min(high - sum, axes[solved].Max);
        for (var rhs = min; rhs <= max; ++rhs) {
          if (--budget < 0)
            return null;
          if (Solve(first[solved], second[solved], rhs, trips[solved],
              ranges[solved].Min, ranges[solved].Max) is not null)
            return true;
        }
        return false;
      }
      if (axis == solved)
        return Search(axis + 1, sum, remainingMin, remainingMax);

      var a = (BigInteger)first[axis];
      var b = (BigInteger)second[axis];
      var (lo, hi) = ranges[axis];
      var nextMin = remainingMin - axes[axis].Min;
      var nextMax = remainingMax - axes[axis].Max;
      if (a == b) {
        if (a.IsZero)
          return Search(axis + 1, sum, nextMin, nextMax);
        for (var d = lo; d <= hi; ++d)
          if (Search(axis + 1, sum - b * d, nextMin, nextMax) is not false)
            return budget < 0 ? null : true;
        return false;
      }

      for (long x = 0; x < trips[axis]; ++x) {
        var yMin = Math.Max(0, x + lo);
        var yMax = Math.Min(trips[axis] - 1, x + hi);
        for (var y = yMin; y <= yMax; ++y)
          if (Search(axis + 1, sum + a * x - b * y, nextMin, nextMax) is not false)
            return budget < 0 ? null : true;
      }
      return false;
    }
  }

  private static BigInteger Work(long a, long b, long trips, IrDependenceDirection direction)
    => a == b || direction == IrDependenceDirection.Equal ? trips : (BigInteger)trips * trips;

  private static (BigInteger Min, BigInteger Max) Bounds(
      long a, long b, long last, IrDependenceDirection direction) {
    BigInteger x = a, y = b;
    if (direction == IrDependenceDirection.Equal) {
      var end = (x - y) * last;
      return (BigInteger.Min(0, end), BigInteger.Max(0, end));
    }
    if (direction == IrDependenceDirection.Greater)
      (x, y) = (-y, -x);
    var p = -y;
    var q = -y * last;
    var r = x * (last - 1) - y * last;
    return (BigInteger.Min(p, BigInteger.Min(q, r)), BigInteger.Max(p, BigInteger.Max(q, r)));
  }

  // Solve a*x - b*y = rhs, with 0 <= x,y < trips and a bound on y-x.
  // All solutions of the Diophantine equation lie on one integer-parameter line.
  private static Solutions? Solve(long a, long b, BigInteger rhs, long trips, long deltaMin, long deltaMax) {
    if (a == 0 && b == 0)
      return rhs.IsZero ? new Solutions(deltaMin, 0, 0, 0) : null;

    BigInteger coefficientX = a, coefficientY = -(BigInteger)b;
    var (gcd, u, v) = ExtendedGcd(BigInteger.Abs(coefficientX), BigInteger.Abs(coefficientY));
    if (rhs % gcd != 0)
      return null;
    var factor = rhs / gcd;
    var x = u * factor * coefficientX.Sign;
    var y = v * factor * coefficientY.Sign;
    var dx = coefficientY / gcd;
    var dy = -coefficientX / gcd;
    BigInteger? low = null, high = null;
    if (!Constrain(x, dx, 0, trips - 1, ref low, ref high)
        || !Constrain(y, dy, 0, trips - 1, ref low, ref high)
        || !Constrain(y - x, dy - dx, deltaMin, deltaMax, ref low, ref high))
      return null;
    var first = low!.Value;
    var last = high!.Value;
    // A constant distance can be returned directly; otherwise keep its parameterization.
    return dy == dx ? new(y - x, 0, first, last) : new(y - x, dy - dx, first, last);
  }

  private static bool Constrain(BigInteger origin, BigInteger step, BigInteger min, BigInteger max,
      ref BigInteger? low, ref BigInteger? high) {
    if (step.IsZero)
      return origin >= min && origin <= max;
    if (step.Sign < 0) {
      step = -step;
      (min, max) = (-max, -min);
      origin = -origin;
    }
    var lower = -Floor(origin - min, step);
    var upper = Floor(max - origin, step);
    low = low is { } l ? BigInteger.Max(l, lower) : lower;
    high = high is { } h ? BigInteger.Min(h, upper) : upper;
    return low.Value <= high.Value;
  }

  private static BigInteger Floor(BigInteger value, BigInteger divisor) {
    var quotient = BigInteger.DivRem(value, divisor, out var remainder);
    return remainder.Sign < 0 ? quotient - 1 : quotient;
  }

  private static bool ContainsMultiple(BigInteger low, BigInteger high, BigInteger factor)
    => low <= high && (factor.IsZero ? low <= 0 && high >= 0
      : -Floor(-low, factor) <= Floor(high, factor));

  private static (BigInteger Gcd, BigInteger U, BigInteger V) ExtendedGcd(BigInteger a, BigInteger b) {
    BigInteger u = 1, v = 0, nextU = 0, nextV = 1;
    while (!b.IsZero) {
      var q = a / b;
      (a, b) = (b, a - q * b);
      (u, nextU) = (nextU, u - q * nextU);
      (v, nextV) = (nextV, v - q * nextV);
    }
    return (a, u, v);
  }
}
