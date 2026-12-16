using System.Numerics;
using KnownBits = PowerBasic.Compiler.Ir.Analysis.IrKnownBitsAnalysis.KnownBits;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>The conservative reduced product in both mathematical and unsigned pattern space.</summary>
internal readonly record struct ReducedIntegerFacts(
    ValueRange Range, KnownBits Bits, ValueCongruence Congruence, ulong PatternLo, ulong PatternHi) {

  internal static bool Supports(IrType type) => type.IsInteger && type.Bits is > 0 and <= 64;

  internal static ulong Mask(int width) => width == 64 ? ulong.MaxValue : (1UL << width) - 1;

  internal static ReducedIntegerFacts Unknown(IrType type) {
    var width = Supports(type) ? type.Bits : 0;
    return new(ValueRange.OfType(type), new(width, 0, 0), ValueCongruence.Unknown, 0,
      width == 0 ? 0 : Mask(width));
  }

  /// <summary>Exchange information without ever turning an inconsistent product into a proof.</summary>
  internal static ReducedIntegerFacts Reduce(
      IrType type, ValueRange range, KnownBits bits, ValueCongruence congruence) {
    if (!Supports(type) || range.IsEmpty)
      return Unknown(type);
    var width = type.Bits;
    var span = BigInteger.One << width;
    var mask = Mask(width);
    if (bits.Width != width)
      bits = new(width, 0, 0);
    if ((bits.Zero & bits.One) != 0)
      return Unknown(type);
    // ValueRange cannot express the upper half of an unsigned 64-bit interval.
    if (type.IsUnsigned && width == 64 && range.Lo < 0)
      range = ValueRange.Top;

    ReducedIntegerFacts result = Unknown(type);
    for (var round = 0; round < 3; ++round) {
      var combined = congruence.Meet(_FromBits(bits));
      if (combined is not { } intersection)
        return Unknown(type);
      congruence = intersection;

      // Every multiple of the modulus preserves its low power-of-two factor.
      var lowMask = (ulong)(BigInteger.GreatestCommonDivisor(congruence.Modulus, span) - 1);
      var lowOne = (ulong)(congruence.Residue & lowMask);
      bits = new(width, bits.Zero | (lowMask & ~lowOne), bits.One | lowOne);
      if ((bits.Zero & bits.One) != 0)
        return Unknown(type);

      var hull = _Hull(type, range, bits, congruence, span);
      if (hull is not { } reduced)
        return Unknown(type);
      var nextBits = new KnownBits(width, bits.Zero | reduced.Bits.Zero, bits.One | reduced.Bits.One);
      if ((nextBits.Zero & nextBits.One) != 0)
        return Unknown(type);
      var nextCongruence = reduced.PatternLo == reduced.PatternHi
        ? ValueCongruence.Exact(reduced.PatternLo) : congruence;
      result = new(reduced.Range, nextBits, nextCongruence, reduced.PatternLo, reduced.PatternHi);
      if (range == result.Range && bits == result.Bits && congruence == result.Congruence)
        break;
      (range, bits, congruence) = (result.Range, result.Bits, result.Congruence);
    }
    return result;
  }

  private static ValueCongruence _FromBits(KnownBits bits) {
    var count = Math.Min(bits.Width, BitOperations.TrailingZeroCount(~(bits.Zero | bits.One)));
    if (count == bits.Width)
      return ValueCongruence.Exact(bits.One & Mask(bits.Width));
    return count == 0 ? ValueCongruence.Unknown
      : new(BigInteger.One << count, bits.One & Mask(count));
  }

  private static ReducedIntegerFacts? _Hull(
      IrType type, ValueRange range, KnownBits bits, ValueCongruence congruence, BigInteger span) {
    var signed = type.Signed && !type.IsBool;
    var mask = Mask(type.Bits);
    if (!signed) {
      var lo = BigInteger.Max(0, range.Lo);
      var hi = type.Bits == 64 && range.IsTop ? span - 1 : BigInteger.Min(mask, range.Hi);
      return _Segment(type.Bits, lo, hi, 0, bits, congruence);
    }

    // Negative signed numbers occupy the upper half of unsigned pattern space.
    // Split at the sign boundary instead of treating a signed interval as an unsigned one.
    var positive = _Segment(type.Bits, BigInteger.Max(0, range.Lo),
      BigInteger.Min((span >> 1) - 1, range.Hi), 0, bits, congruence);
    var negative = _Segment(type.Bits, BigInteger.Max(-(span >> 1), range.Lo) + span,
      BigInteger.Min(-1, range.Hi) + span, span, bits, congruence);
    if (positive is not { } p)
      return negative;
    if (negative is not { } n)
      return positive;
    return new(p.Range.Join(n.Range), new(type.Bits, p.Bits.Zero & n.Bits.Zero, p.Bits.One & n.Bits.One),
      congruence, p.PatternLo, n.PatternHi);
  }

  private static ReducedIntegerFacts? _Segment(int width, BigInteger lo, BigInteger hi,
      BigInteger offset, KnownBits bits, ValueCongruence congruence) {
    var mask = Mask(width);
    lo = BigInteger.Max(lo, bits.One);
    hi = BigInteger.Min(hi, mask & ~bits.Zero);
    if (!congruence.TryTighten(ref lo, ref hi))
      return null;

    var first = (ulong)lo;
    var last = (ulong)hi;
    var differing = first ^ last;
    var varying = differing == 0 ? 0UL : ulong.MaxValue >> BitOperations.LeadingZeroCount(differing);
    var fixedMask = mask & ~varying;
    var common = new KnownBits(width, ~first & fixedMask, first & fixedMask);
    var range = hi - offset > long.MaxValue ? ValueRange.Top
      : new ValueRange((long)(lo - offset), (long)(hi - offset));
    return new(range, common, congruence, first, last);
  }
}
