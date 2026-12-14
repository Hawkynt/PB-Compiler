using System.Numerics;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>A normalized congruence of non-negative fixed-width bit patterns; modulus zero is exact.</summary>
public readonly record struct ValueCongruence {
  public static readonly ValueCongruence Unknown = new(BigInteger.One, BigInteger.Zero);

  public BigInteger Modulus { get; }
  public BigInteger Residue { get; }

  public ValueCongruence(BigInteger modulus, BigInteger residue) {
    ArgumentOutOfRangeException.ThrowIfNegative(modulus);
    this.Modulus = modulus;
    this.Residue = modulus.IsZero ? residue : _Mod(residue, modulus);
  }

  public static ValueCongruence Exact(BigInteger pattern) => new(BigInteger.Zero, pattern);

  public bool Contains(BigInteger pattern)
    => this.Modulus.IsZero ? pattern == this.Residue : _Mod(pattern - this.Residue, this.Modulus).IsZero;

  /// <summary>Least congruence containing both operands.</summary>
  public ValueCongruence Join(ValueCongruence other)
    => new(_Gcd(_Gcd(this.Modulus, other.Modulus), this.Residue - other.Residue), this.Residue);

  public ValueCongruence Add(ValueCongruence other)
    => new(_Gcd(this.Modulus, other.Modulus), this.Residue + other.Residue);

  public ValueCongruence Subtract(ValueCongruence other)
    => new(_Gcd(this.Modulus, other.Modulus), this.Residue - other.Residue);

  public ValueCongruence Multiply(ValueCongruence other)
    => new(_Gcd(_Gcd(this.Modulus * other.Modulus, this.Modulus * other.Residue),
      other.Modulus * this.Residue), this.Residue * other.Residue);

  /// <summary>Reduce modulo the storage width; odd factors cannot survive arbitrary wrap.</summary>
  public ValueCongruence Wrap(int width) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
    ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 64);
    var span = BigInteger.One << width;
    return this.Modulus.IsZero
      ? Exact(_Mod(this.Residue, span))
      : new(_Gcd(this.Modulus, span), this.Residue);
  }

  public bool MayIntersect(ValueCongruence other) {
    var gcd = _Gcd(this.Modulus, other.Modulus);
    var delta = this.Residue - other.Residue;
    return gcd.IsZero ? delta.IsZero : _Mod(delta, gcd).IsZero;
  }

  /// <summary>Intersection by the generalized Chinese remainder theorem.</summary>
  public ValueCongruence? Meet(ValueCongruence other) {
    if (this == other)
      return this;
    if (this.Modulus.IsZero)
      return other.Contains(this.Residue) ? this : null;
    if (other.Modulus.IsZero)
      return this.Contains(other.Residue) ? other : null;
    if (this.Modulus.IsOne)
      return other;
    if (other.Modulus.IsOne)
      return this;
    var gcd = _Gcd(this.Modulus, other.Modulus);
    var delta = other.Residue - this.Residue;
    if (!_Mod(delta, gcd).IsZero)
      return null;
    var right = other.Modulus / gcd;
    if (right.IsOne)
      return this;
    var inverse = _Inverse(this.Modulus / gcd, right);
    var step = _Mod(delta / gcd * inverse, right);
    return new(this.Modulus * right, this.Residue + this.Modulus * step);
  }

  /// <summary>First and last members of the congruence inside a closed pattern interval.</summary>
  internal bool TryTighten(ref BigInteger lo, ref BigInteger hi) {
    if (this.Modulus.IsZero) {
      lo = BigInteger.Max(lo, this.Residue);
      hi = BigInteger.Min(hi, this.Residue);
    } else {
      lo += _Mod(this.Residue - lo, this.Modulus);
      hi -= _Mod(hi - this.Residue, this.Modulus);
    }
    return lo <= hi;
  }

  private static BigInteger _Gcd(BigInteger a, BigInteger b) => BigInteger.GreatestCommonDivisor(a, b);

  private static BigInteger _Mod(BigInteger value, BigInteger modulus) {
    var remainder = value % modulus;
    return remainder.Sign < 0 ? remainder + modulus : remainder;
  }

  private static BigInteger _Inverse(BigInteger value, BigInteger modulus) {
    var (a, b) = (value, modulus);
    var (x, y) = (BigInteger.One, BigInteger.Zero);
    while (!b.IsZero) {
      var quotient = a / b;
      (a, b) = (b, a - quotient * b);
      (x, y) = (y, x - quotient * y);
    }
    return x;
  }
}
