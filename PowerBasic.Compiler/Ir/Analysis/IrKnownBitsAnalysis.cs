namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Conservative known-zero/known-one facts for fixed-width integer SSA values.
///
/// <para>
/// This is a deliberately small abstract domain rather than a second constant folder. It answers the
/// question bitwise transforms actually ask: which result bits are guaranteed zero or one for every
/// execution? The domain understands exact constants, bitwise AND/OR/XOR, shifts by a constant,
/// integer truncation/extension, selects and cycle-safe phi meets, and the low zero bits of a sum or
/// product - <c>n * 4</c> ends in two zeros whatever <c>n</c> is. Unsupported operations remain unknown.
/// </para>
/// </summary>
public sealed class IrKnownBitsAnalysis {

  /// <summary>Bit facts for one integer value. Known-zero and known-one masks are always disjoint.</summary>
  public readonly record struct KnownBits(int Width, ulong Zero, ulong One) {
    /// <summary>True when every bit selected by <paramref name="mask"/> is known zero.</summary>
    public bool AreZero(ulong mask)
      => this.Width > 0 && (this.Zero & (mask & Mask(this.Width))) == (mask & Mask(this.Width));

    /// <summary>True when every bit selected by <paramref name="mask"/> is known one.</summary>
    public bool AreOne(ulong mask)
      => this.Width > 0 && (this.One & (mask & Mask(this.Width))) == (mask & Mask(this.Width));
  }

  private const int _MAX_DEPTH = 64;
  private readonly Dictionary<IrValue, KnownBits> _cache = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<IrValue> _computing = new(ReferenceEqualityComparer.Instance);

  /// <summary>Creates an empty known-bits cache. The analysis is value-driven and does not need a CFG upfront.</summary>
  public IrKnownBitsAnalysis() { }

  /// <summary>Compatibility constructor for callers that conceptually bind analyses to one function.</summary>
  public IrKnownBitsAnalysis(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
  }

  /// <summary>Returns conservative known-zero/known-one masks for <paramref name="value"/>.</summary>
  public KnownBits For(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    if (!value.Type.IsInteger || value.Type.Bits is <= 0 or > 64)
      return default;
    if (this._cache.TryGetValue(value, out var cached))
      return cached;
    return this.Compute(value, _MAX_DEPTH);
  }

  private KnownBits Compute(IrValue value, int depth) {
    if (this._cache.TryGetValue(value, out var cached))
      return cached;
    var width = value.Type.IsInteger ? value.Type.Bits : 0;
    if (width is <= 0 or > 64 || depth <= 0 || !this._computing.Add(value))
      return Unknown(width);

    try {
      var result = value switch {
        IrConstantInt constant => Exact(constant),
        IrBinary binary => this.Binary(binary, depth - 1),
        IrCast cast => this.Cast(cast, depth - 1),
        IrSelect select => Meet(this.Compute(select.IfTrue, depth - 1), this.Compute(select.IfFalse, depth - 1)),
        IrPhi phi => this.Phi(phi, depth - 1),
        _ => Unknown(width),
      };
      this._cache[value] = result;
      return result;
    } finally {
      this._computing.Remove(value);
    }
  }

  private KnownBits Binary(IrBinary binary, int depth)
    => TransferBinary(binary, this.Compute(binary.Lhs, depth), this.Compute(binary.Rhs, depth));

  internal static KnownBits TransferBinary(IrBinary binary, KnownBits left, KnownBits right) {
    var mask = Mask(binary.Type.Bits);
    return binary.Op switch {
      IrBinaryOp.And => new(binary.Type.Bits,
        (left.Zero | right.Zero) & mask,
        (left.One & right.One) & mask),
      IrBinaryOp.Or => new(binary.Type.Bits,
        (left.Zero & right.Zero) & mask,
        (left.One | right.One) & mask),
      IrBinaryOp.Xor => new(binary.Type.Bits,
        ((left.Zero & right.Zero) | (left.One & right.One)) & mask,
        ((left.Zero & right.One) | (left.One & right.Zero)) & mask),
      // the low zero bits of a product add up, and a sum or difference keeps the fewer of them -
      // carries only move upwards
      IrBinaryOp.Mul => LowZeros(binary.Type.Bits, TrailingZeros(left) + TrailingZeros(right)),
      IrBinaryOp.Add or IrBinaryOp.Sub => LowZeros(binary.Type.Bits, Math.Min(TrailingZeros(left), TrailingZeros(right))),
      IrBinaryOp.Shl when binary.Rhs is IrConstantInt { Value: var count } && count >= 0 && count < binary.Type.Bits
        => new(binary.Type.Bits, ((left.Zero << (int)count) | ((1UL << (int)count) - 1)) & mask, (left.One << (int)count) & mask),
      IrBinaryOp.LShr when binary.Rhs is IrConstantInt { Value: var count } && count >= 0 && count < binary.Type.Bits
        => new(binary.Type.Bits, ((left.Zero >> (int)count) | (mask & ~(mask >> (int)count))) & mask, (left.One >> (int)count) & mask),
      _ => Unknown(binary.Type.Bits),
    };
  }

  /// <summary>How many low bits of a value are known zero.</summary>
  private static int TrailingZeros(KnownBits bits) {
    var count = 0;
    while (count < bits.Width && (bits.Zero & (1UL << count)) != 0)
      ++count;
    return count;
  }

  private static KnownBits LowZeros(int width, int count)
    => new(width, Mask(Math.Min(count, width)), 0);

  private KnownBits Cast(IrCast cast, int depth)
    => TransferCast(cast, this.Compute(cast.Value, depth));

  internal static KnownBits TransferCast(IrCast cast, KnownBits source) {
    if (!cast.Value.Type.IsInteger || !cast.Type.IsInteger
        || cast.Value.Type.Bits is <= 0 or > 64 || cast.Type.Bits is <= 0 or > 64)
      return Unknown(cast.Type.Bits);
    var sourceMask = Mask(cast.Value.Type.Bits);
    var targetMask = Mask(cast.Type.Bits);
    return cast.Op switch {
      IrCastOp.Trunc => new(cast.Type.Bits, source.Zero & targetMask, source.One & targetMask),
      IrCastOp.ZExt => new(cast.Type.Bits,
        (source.Zero | (targetMask & ~sourceMask)) & targetMask,
        source.One & sourceMask),
      IrCastOp.SExt when cast.Value.Type.Bits > 0 => SignExtend(source, cast.Value.Type.Bits, cast.Type.Bits),
      IrCastOp.BitCast when cast.Value.Type.SameStorage(cast.Type)
        => new(cast.Type.Bits, source.Zero & targetMask, source.One & targetMask),
      _ => Unknown(cast.Type.Bits),
    };
  }

  private KnownBits Phi(IrPhi phi, int depth) {
    KnownBits? result = null;
    var invariantMask = Mask(phi.Type.Bits);
    foreach (var incoming in phi.Operands) {
      if (ReferenceEquals(incoming, phi))
        continue;
      // Adding/subtracting a multiple of 2^k preserves the low k bits even
      // when the recurrence wraps. Seed them from every non-recurrence edge.
      if (ConstantStep(phi, incoming) is { } step) {
        invariantMask &= Mask(TrailingZeros(Exact(step)));
        continue;
      }
      var bits = this.Compute(incoming, depth);
      result = result is { } current ? Meet(current, bits) : bits;
    }
    return result is { } seed
      ? new(phi.Type.Bits, seed.Zero & invariantMask, seed.One & invariantMask)
      : Unknown(phi.Type.Bits);
  }

  private static IrConstantInt? ConstantStep(IrPhi phi, IrValue incoming) {
    if (incoming is not IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub } update
        || !Equals(update.Type, phi.Type))
      return null;
    if (ReferenceEquals(update.Lhs, phi) && update.Rhs is IrConstantInt right && Equals(right.Type, phi.Type))
      return right;
    return update.Op == IrBinaryOp.Add && ReferenceEquals(update.Rhs, phi)
      && update.Lhs is IrConstantInt left && Equals(left.Type, phi.Type) ? left : null;
  }

  private static KnownBits SignExtend(KnownBits source, int sourceWidth, int targetWidth) {
    var sourceMask = Mask(sourceWidth);
    var targetMask = Mask(targetWidth);
    var high = targetMask & ~sourceMask;
    var signBit = 1UL << (sourceWidth - 1);
    var zero = source.Zero & sourceMask;
    var one = source.One & sourceMask;
    if ((zero & signBit) != 0)
      zero |= high;
    else if ((one & signBit) != 0)
      one |= high;
    return new(targetWidth, zero & targetMask, one & targetMask);
  }

  private static KnownBits Exact(IrConstantInt constant) {
    var mask = Mask(constant.Type.Bits);
    var bits = unchecked((ulong)constant.Value) & mask;
    return new(constant.Type.Bits, (~bits) & mask, bits);
  }

  private static KnownBits Meet(KnownBits left, KnownBits right) {
    if (left.Width <= 0 || right.Width <= 0 || left.Width != right.Width)
      return Unknown(Math.Max(left.Width, right.Width));
    var mask = Mask(left.Width);
    return new(left.Width, (left.Zero & right.Zero) & mask, (left.One & right.One) & mask);
  }

  private static KnownBits Unknown(int width) => new(width, 0, 0);

  private static ulong Mask(int width) => width switch {
    <= 0 => 0,
    >= 64 => ulong.MaxValue,
    _ => (1UL << width) - 1,
  };
}
