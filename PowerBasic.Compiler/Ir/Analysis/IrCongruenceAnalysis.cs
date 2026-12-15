using System.Numerics;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>Value-driven arithmetic congruences, with range proofs for non-wrapping operations.</summary>
public sealed class IrCongruenceAnalysis {

  private const int _MAX_DEPTH = 64;
  private readonly IrRangeAnalysis? _ranges;
  private readonly Dictionary<IrValue, Congruence> _cache = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<IrValue> _computing = new(ReferenceEqualityComparer.Instance);

  internal IrCongruenceAnalysis(IrRangeAnalysis? ranges) => this._ranges = ranges;

  // A positive modulus denotes a residue class; zero denotes a single exact integer.
  private readonly record struct Congruence(BigInteger Modulus, BigInteger Residue) {
    public static readonly Congruence Unknown = new(BigInteger.One, BigInteger.Zero);

    public static Congruence Create(BigInteger modulus, BigInteger residue) {
      modulus = BigInteger.Abs(modulus);
      return new(modulus, modulus.IsZero ? residue : (residue % modulus + modulus) % modulus);
    }

    public bool Allows(BigInteger candidate)
      => this.Modulus.IsZero ? candidate == this.Residue : (candidate - this.Residue) % this.Modulus == 0;

    public Congruence Join(Congruence other)
      => Create(Gcd(Gcd(this.Modulus, other.Modulus), this.Residue - other.Residue), this.Residue);

    public Congruence Add(Congruence other)
      => Create(Gcd(this.Modulus, other.Modulus), this.Residue + other.Residue);

    public Congruence Subtract(Congruence other)
      => Create(Gcd(this.Modulus, other.Modulus), this.Residue - other.Residue);

    public Congruence Multiply(Congruence other)
      => Create(Gcd(Gcd(this.Modulus * other.Modulus, this.Modulus * other.Residue),
        other.Modulus * this.Residue), this.Residue * other.Residue);

    public Congruence Wrap(IrType type) {
      var widthModulus = BigInteger.One << type.Bits;
      return this.Modulus.IsZero
        ? new(BigInteger.Zero, Interpret(this.Residue, type))
        : Create(Gcd(this.Modulus, widthModulus), this.Residue);
    }

    private static BigInteger Gcd(BigInteger left, BigInteger right)
      => BigInteger.GreatestCommonDivisor(left, right);
  }

  /// <summary>Decides equality or inequality only when a residue class excludes the constant.</summary>
  public bool? Decide(IrCmp comparison) {
    ArgumentNullException.ThrowIfNull(comparison);
    if (comparison.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne))
      return null;
    var (value, constant) = comparison.Rhs is IrConstantInt r ? (comparison.Lhs, r)
      : comparison.Lhs is IrConstantInt l ? (comparison.Rhs, l) : (null, null);
    if (value is null || constant is null || value is IrConstantInt || !Supported(value.Type)
        || !value.Type.SameStorage(constant.Type))
      return null;
    var fact = this.Compute(value, _MAX_DEPTH);
    return fact.Allows(Interpret(constant.ZeroExtended, value.Type)) ? null : comparison.Pred == IrCmpPred.Ne;
  }

  private Congruence Compute(IrValue value, int depth) {
    if (!Supported(value.Type) || depth <= 0)
      return Congruence.Unknown;
    if (this._cache.TryGetValue(value, out var cached))
      return cached;
    if (!this._computing.Add(value))
      return Congruence.Unknown;

    try {
      var result = value switch {
        IrConstantInt constant => new Congruence(BigInteger.Zero, Interpret(constant.ZeroExtended, constant.Type)),
        IrBinary binary => this.Binary(binary, depth - 1),
        IrCast cast => this.Cast(cast, depth - 1),
        IrSelect select => this.Join(select.Type, [select.IfTrue, select.IfFalse], depth - 1),
        IrPhi phi => this.Join(phi.Type, phi.Operands, depth - 1),
        _ => Congruence.Unknown,
      };
      this._cache[value] = result;
      return result;
    } finally {
      this._computing.Remove(value);
    }
  }

  private Congruence Binary(IrBinary binary, int depth) {
    if (binary.Op is not (IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul)
        || binary.Lhs.Type != binary.Type || binary.Rhs.Type != binary.Type)
      return Congruence.Unknown;
    var left = this.Compute(binary.Lhs, depth);
    var right = this.Compute(binary.Rhs, depth);
    var result = binary.Op switch {
      IrBinaryOp.Add => left.Add(right),
      IrBinaryOp.Sub => left.Subtract(right),
      _ => left.Multiply(right),
    };
    if (result.Modulus.IsZero)
      return result.Wrap(binary.Type);
    if (result.Modulus.IsOne)
      return result;
    // Mathematical congruences with odd factors survive only when the operation cannot wrap.
    // Reducing by gcd with 2^width is sound even when the interval is unknown.
    return result.Modulus <= (BigInteger.One << binary.Type.Bits) && this.CannotWrap(binary)
      ? result : result.Wrap(binary.Type);
  }

  private bool CannotWrap(IrBinary binary) {
    // ValueRange is long-based and cannot represent the whole unsigned 64-bit domain.
    if (binary.Type is { Bits: 64, IsUnsigned: true }
        || this._ranges is null || binary.Parent is not { } block)
      return false;
    var left = this.RangeAt(binary.Lhs, block);
    var right = this.RangeAt(binary.Rhs, block);
    if (!Fits(left, binary.Type) || !Fits(right, binary.Type))
      return false;
    var result = binary.Op switch {
      IrBinaryOp.Add => left.Add(right),
      IrBinaryOp.Sub => left.Subtract(right),
      _ => left.Multiply(right),
    };
    return Fits(result, binary.Type);
  }

  private Congruence Cast(IrCast cast, int depth) {
    var source = cast.Value.Type;
    if (!Supported(source))
      return Congruence.Unknown;
    var fact = this.Compute(cast.Value, depth);
    if (fact.Modulus.IsOne)
      return fact;
    return cast.Op switch {
      IrCastOp.SExt when source.Signed && !source.IsBool && cast.Type.Signed && cast.Type.Bits > source.Bits
        => fact,
      IrCastOp.ZExt when (source.IsUnsigned || source.IsBool) && cast.Type.Bits > source.Bits
        => fact,
      IrCastOp.Trunc when cast.Type.Bits < source.Bits => this.Truncate(cast, fact),
      IrCastOp.BitCast when source == cast.Type => fact,
      IrCastOp.BitCast when source.SameStorage(cast.Type) => fact.Wrap(cast.Type),
      _ => Congruence.Unknown,
    };
  }

  private Congruence Truncate(IrCast cast, Congruence fact)
    => !fact.Modulus.IsZero && cast.Value.Type is not { Bits: 64, IsUnsigned: true }
      && cast.Parent is { } block && Fits(this.RangeAt(cast.Value, block), cast.Type)
      ? fact : fact.Wrap(cast.Type);

  private Congruence Join(IrType type, IEnumerable<IrValue> values, int depth) {
    Congruence? result = null;
    foreach (var value in values) {
      if (value.Type != type)
        return Congruence.Unknown;
      var next = this.Compute(value, depth);
      result = result is { } current ? current.Join(next) : next;
      if (result.Value.Modulus.IsOne)
        break;
    }
    return result ?? Congruence.Unknown;
  }

  private ValueRange RangeAt(IrValue value, IrBasicBlock block) {
    if (value is IrConstantInt constant) {
      var integer = Interpret(constant.ZeroExtended, constant.Type);
      return integer >= long.MinValue && integer <= long.MaxValue ? ValueRange.Of((long)integer) : ValueRange.Top;
    }
    return this._ranges?.RangeAt(value, block) ?? ValueRange.Top;
  }

  private static bool Supported(IrType type) => type.IsInteger && type.Bits is > 0 and <= 64;

  private static bool Fits(ValueRange range, IrType type) {
    if (range.IsTop || range.IsEmpty)
      return false;
    var signed = type.Signed && !type.IsBool;
    var limit = BigInteger.One << (signed ? type.Bits - 1 : type.Bits);
    return range.Lo >= (signed ? -limit : BigInteger.Zero) && range.Hi < limit;
  }

  private static BigInteger Interpret(BigInteger value, IrType type) {
    var modulus = BigInteger.One << type.Bits;
    var bits = (value % modulus + modulus) % modulus;
    return type.Signed && !type.IsBool && bits >= (modulus >> 1) ? bits - modulus : bits;
  }
}
