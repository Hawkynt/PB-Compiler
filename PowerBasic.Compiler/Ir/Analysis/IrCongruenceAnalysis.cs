using System.Numerics;
using KnownBits = PowerBasic.Compiler.Ir.Analysis.IrKnownBitsAnalysis.KnownBits;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Fixed-width SSA congruences, with reduction against the independently solved ranges and known bits.
/// A bounded optimistic fixed point handles loop phis; its answers are discarded if it does not settle.
/// </summary>
public sealed class IrCongruenceAnalysis {
  private const int _MAX_SWEEPS = 80;
  private const int _REFINE_DEPTH = 8;
  private readonly IrFunction _function;
  private readonly IrRangeAnalysis? _ranges;
  private readonly IrKnownBitsAnalysis _bits;
  private readonly Dictionary<IrValue, ReducedIntegerFacts> _seeds = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrValue, ReducedIntegerFacts> _global = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<(IrValue Value, IrBasicBlock Block), ReducedIntegerFacts> _points = new();
  private bool _solved;

  internal IrCongruenceAnalysis(IrFunction function, IrRangeAnalysis? ranges, IrKnownBitsAnalysis bits) {
    this._function = function;
    this._ranges = ranges;
    this._bits = bits;
  }

  /// <summary>The interval analysis the product is reduced against, if the function has one.</summary>
  internal IrRangeAnalysis? Ranges => this._ranges;

  /// <summary>Congruence of an SSA value everywhere in the function.</summary>
  public ValueCongruence For(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    return this.FactsFor(value).Congruence;
  }

  internal ReducedIntegerFacts FactsFor(IrValue value) {
    if (value is not IrInstruction || !ReducedIntegerFacts.Supports(value.Type))
      return this._Seed(value);
    if (!this._solved)
      this._Solve();
    return this._global.TryGetValue(value, out var fact) ? fact : this._Seed(value);
  }

  /// <summary>Congruence of the value as its type interprets it (signed or unsigned), not of its bit pattern.</summary>
  internal ValueCongruence MathematicalFor(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    return this._Mathematical(value, _MAX_MATHEMATICAL_DEPTH);
  }

  internal ReducedIntegerFacts FactsAt(IrValue value, IrBasicBlock block)
    => this._Refine(value, block, _REFINE_DEPTH);

  private ReducedIntegerFacts _Seed(IrValue value) {
    if (!ReducedIntegerFacts.Supports(value.Type))
      return ReducedIntegerFacts.Unknown(value.Type);
    if (this._seeds.TryGetValue(value, out var existing))
      return existing;
    var range = this._ranges?.RangeOf(value) ?? ValueRange.OfType(value.Type);
    var congruence = value is IrConstantInt c ? ValueCongruence.Exact(c.ZeroExtended) : ValueCongruence.Unknown;
    var seed = ReducedIntegerFacts.Reduce(value.Type, range, this._bits.For(value), congruence);
    this._seeds[value] = seed;
    return seed;
  }

  private void _Solve() {
    var instructions = this._function.AllInstructions.Where(i => ReducedIntegerFacts.Supports(i.Type)).ToArray();
    var pending = instructions.ToHashSet(ReferenceEqualityComparer.Instance);
    ReducedIntegerFacts? Operand(IrValue value)
      => this._global.TryGetValue(value, out var fact) ? fact
        : value is IrInstruction instruction && pending.Contains(instruction) ? null : this._Seed(value);

    // Only the congruence ascends from bottom; the other two domains are independent, stable
    // over-approximations. Joining the old congruence prevents a loop from cycling between guesses.
    for (var sweep = 0; sweep < _MAX_SWEEPS; ++sweep) {
      var changed = false;
      foreach (var instruction in instructions) {
        var seed = this._Seed(instruction);
        if (_TransferCongruence(instruction, Operand, seed.Congruence) is not { } candidate)
          continue;
        if (this._global.TryGetValue(instruction, out var before))
          candidate = before.Congruence.Join(candidate);
        var after = ReducedIntegerFacts.Reduce(instruction.Type, seed.Range, seed.Bits, candidate);
        if (this._global.TryGetValue(instruction, out before) && before == after)
          continue;
        this._global[instruction] = after;
        changed = true;
      }
      if (!changed && this._global.Count == instructions.Length) {
        this._solved = true;
        return;
      }
      if (!changed)
        break;
    }

    // An unfinished optimistic solve (including a seedless cycle) is not a proof.
    this._global.Clear();
    this._solved = true;
  }

  private static ValueCongruence? _TransferCongruence(IrInstruction instruction,
      Func<IrValue, ReducedIntegerFacts?> operand, ValueCongruence fallback) {
    switch (instruction) {
      case IrPhi phi:
        ValueCongruence? joined = null;
        foreach (var incoming in phi.Operands)
          if (operand(incoming) is { } fact)
            joined = joined is { } prior ? prior.Join(fact.Congruence) : fact.Congruence;
        return joined;
      case IrSelect select:
        var left = operand(select.IfTrue)?.Congruence;
        var right = operand(select.IfFalse)?.Congruence;
        return left is { } l && right is { } r ? l.Join(r) : left ?? right;
      case IrBinary binary when binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl:
        return operand(binary.Lhs) is { } lhs && operand(binary.Rhs) is { } rhs
          ? _Arithmetic(binary, lhs, rhs).Congruence : null;
      case IrCast cast when ReducedIntegerFacts.Supports(cast.Value.Type)
          && cast.Op is IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt or IrCastOp.BitCast:
        return operand(cast.Value) is { } source ? _Cast(cast, source) : null;
      default:
        return fallback;
    }
  }

  private static (ValueCongruence Congruence, ValueRange Range) _Arithmetic(
      IrBinary binary, ReducedIntegerFacts lhs, ReducedIntegerFacts rhs) {
    var width = binary.Type.Bits;
    var l = lhs.Congruence;
    var r = rhs.Congruence;
    BigInteger lo, hi;
    ValueCongruence result;
    switch (binary.Op) {
      case IrBinaryOp.Add:
        (lo, hi) = ((BigInteger)lhs.PatternLo + rhs.PatternLo, (BigInteger)lhs.PatternHi + rhs.PatternHi);
        result = l.Add(r);
        break;
      case IrBinaryOp.Sub:
        (lo, hi) = ((BigInteger)lhs.PatternLo - rhs.PatternHi, (BigInteger)lhs.PatternHi - rhs.PatternLo);
        result = l.Subtract(r);
        break;
      case IrBinaryOp.Mul:
        (lo, hi) = ((BigInteger)lhs.PatternLo * rhs.PatternLo, (BigInteger)lhs.PatternHi * rhs.PatternHi);
        result = l.Multiply(r);
        break;
      case IrBinaryOp.Shl when binary.Rhs is IrConstantInt { Value: var count } && count >= 0 && count < width:
        (lo, hi) = ((BigInteger)lhs.PatternLo << (int)count, (BigInteger)lhs.PatternHi << (int)count);
        result = l.Multiply(ValueCongruence.Exact(BigInteger.One << (int)count));
        break;
      default:
        return (ValueCongruence.Unknown, ValueRange.OfType(binary.Type));
    }

    var span = BigInteger.One << width;
    if (lo.Sign < 0 || hi >= span)
      return (result.Wrap(width), ValueRange.OfType(binary.Type));
    return (result, _PatternRange(binary.Type, lo, hi));
  }

  private static ValueRange _PatternRange(IrType type, BigInteger lo, BigInteger hi) {
    var span = BigInteger.One << type.Bits;
    if (type.Signed && !type.IsBool) {
      if (lo >= (span >> 1))
        (lo, hi) = (lo - span, hi - span);
      else if (hi >= (span >> 1))
        return ValueRange.OfType(type);
    }
    return hi > long.MaxValue ? ValueRange.Top : new((long)lo, (long)hi);
  }

  private static ValueCongruence _Cast(IrCast cast, ReducedIntegerFacts source) {
    var width = cast.Type.Bits;
    var from = cast.Value.Type.Bits;
    var congruence = source.Congruence;
    switch (cast.Op) {
      case IrCastOp.Trunc when width < from:
        return source.PatternHi <= ReducedIntegerFacts.Mask(width) ? congruence : congruence.Wrap(width);
      case IrCastOp.ZExt when width >= from:
      case IrCastOp.BitCast when width == from:
        return congruence;
      case IrCastOp.SExt when width >= from:
        var sign = 1UL << (from - 1);
        var adjustment = ValueCongruence.Exact((BigInteger.One << width) - (BigInteger.One << from));
        var negative = congruence.Add(adjustment);
        if (source.PatternHi < sign)
          return congruence;
        if (source.PatternLo >= sign)
          return negative;
        return congruence.Join(negative);
      default:
        return ValueCongruence.Unknown;
    }
  }

  private ReducedIntegerFacts _Refine(IrValue value, IrBasicBlock block, int depth) {
    if (!ReducedIntegerFacts.Supports(value.Type))
      return ReducedIntegerFacts.Unknown(value.Type);
    if (this._points.TryGetValue((value, block), out var cached))
      return cached;
    var global = this.FactsFor(value);
    var range = this._ranges?.RangeAt(value, block) ?? global.Range;
    var intersection = range.Meet(global.Range);
    if (intersection.IsEmpty)
      return ReducedIntegerFacts.Unknown(value.Type);
    var seed = ReducedIntegerFacts.Reduce(value.Type, intersection, global.Bits, global.Congruence);
    if (depth <= 0 || value is not IrInstruction instruction)
      return seed;
    var result = this._WithMathematical(instruction, this._RefineInstruction(instruction, block, depth, seed));
    this._points[(value, block)] = result;
    return result;
  }

  private ReducedIntegerFacts _RefineInstruction(IrInstruction instruction, IrBasicBlock block,
      int depth, ReducedIntegerFacts seed) {
    ReducedIntegerFacts Operand(IrValue value) => this._Refine(value, block, depth - 1);
    var range = seed.Range;
    var bits = seed.Bits;
    var congruence = seed.Congruence;
    switch (instruction) {
      case IrBinary binary when ReducedIntegerFacts.Supports(binary.Lhs.Type)
          && ReducedIntegerFacts.Supports(binary.Rhs.Type): {
        var l = Operand(binary.Lhs);
        var r = Operand(binary.Rhs);
        range = range.Meet(IrRangeAnalysis.EvaluateBinary(binary, l.Range, r.Range).Fit(binary.Type));
        bits = _Combine(bits, IrKnownBitsAnalysis.TransferBinary(binary, l.Bits, r.Bits));
        var arithmetic = _Arithmetic(binary, l, r);
        range = range.Meet(arithmetic.Range);
        if (congruence.Meet(arithmetic.Congruence) is not { } combined)
          return ReducedIntegerFacts.Unknown(instruction.Type);
        congruence = combined;
        break;
      }
      case IrCast cast when ReducedIntegerFacts.Supports(cast.Value.Type): {
        var source = Operand(cast.Value);
        range = range.Meet(IrRangeAnalysis.Widened(cast, source.Range).Fit(cast.Type));
        bits = _Combine(bits, IrKnownBitsAnalysis.TransferCast(cast, source.Bits));
        if (congruence.Meet(_Cast(cast, source)) is not { } combined)
          return ReducedIntegerFacts.Unknown(instruction.Type);
        congruence = combined;
        break;
      }
      case IrSelect select when ReducedIntegerFacts.Supports(select.IfTrue.Type)
          && ReducedIntegerFacts.Supports(select.IfFalse.Type): {
        var left = Operand(select.IfTrue);
        var right = Operand(select.IfFalse);
        var choiceRange = select.IfTrue.Type == select.IfFalse.Type ? left.Range.Join(right.Range)
          : _PatternRange(select.Type, Math.Min(left.PatternLo, right.PatternLo), Math.Max(left.PatternHi, right.PatternHi));
        range = range.Meet(choiceRange);
        bits = _Combine(bits, new(bits.Width, left.Bits.Zero & right.Bits.Zero, left.Bits.One & right.Bits.One));
        if (congruence.Meet(left.Congruence.Join(right.Congruence)) is not { } combined)
          return ReducedIntegerFacts.Unknown(instruction.Type);
        congruence = combined;
        break;
      }
    }
    return ReducedIntegerFacts.Reduce(instruction.Type, range, bits, congruence);
  }

  /// <summary>
  /// Meets a fact with the congruence of the value's mathematical interpretation. Pattern congruences
  /// lose odd factors when a signed value crosses zero (<c>(n AND 7) * -10</c> spans 0 and the top of
  /// pattern space); the mathematical one keeps them while ranges exclude wrap, and translates back to
  /// pattern space once the value is known to stay on one side of zero.
  /// </summary>
  private ReducedIntegerFacts _WithMathematical(IrInstruction instruction, ReducedIntegerFacts fact) {
    var range = fact.Range;
    if (range.IsEmpty || range.IsTop || instruction.Type.IsUnsigned && instruction.Type.Bits == 64)
      return fact;
    var mathematical = this._Mathematical(instruction, _MAX_MATHEMATICAL_DEPTH);
    if (mathematical.Modulus.IsOne)
      return fact;
    ValueCongruence pattern;
    if (range.Lo >= 0)
      pattern = mathematical;
    else if (range.Hi < 0)
      pattern = mathematical.Add(ValueCongruence.Exact(BigInteger.One << instruction.Type.Bits));
    else
      return fact;
    return fact.Congruence.Meet(pattern) is { } combined
      ? ReducedIntegerFacts.Reduce(instruction.Type, range, fact.Bits, combined)
      : fact;
  }

  // Mathematical congruences: residues of the value as its type interprets it (signed or unsigned),
  // not of its bit pattern. Odd factors survive only where ranges prove that arithmetic cannot wrap.
  private const int _MAX_MATHEMATICAL_DEPTH = 64;
  private readonly Dictionary<IrValue, ValueCongruence> _mathematical = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<IrValue> _computingMathematical = new(ReferenceEqualityComparer.Instance);

  private ValueCongruence _Mathematical(IrValue value, int depth) {
    if (!ReducedIntegerFacts.Supports(value.Type) || depth <= 0)
      return ValueCongruence.Unknown;
    if (this._mathematical.TryGetValue(value, out var cached))
      return cached;
    if (!this._computingMathematical.Add(value))
      return ValueCongruence.Unknown;
    try {
      var result = value switch {
        IrConstantInt constant => ValueCongruence.Exact(_Interpret(constant.ZeroExtended, constant.Type)),
        IrBinary binary => this._MathematicalBinary(binary, depth - 1),
        IrCast cast => this._MathematicalCast(cast, depth - 1),
        IrSelect select => this._MathematicalJoin(select.Type, [select.IfTrue, select.IfFalse], depth - 1),
        IrPhi phi => this._MathematicalJoin(phi.Type, phi.Operands, depth - 1),
        _ => ValueCongruence.Unknown,
      };
      this._mathematical[value] = result;
      return result;
    } finally {
      this._computingMathematical.Remove(value);
    }
  }

  private ValueCongruence _MathematicalBinary(IrBinary binary, int depth) {
    if (binary.Op is not (IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul)
        || binary.Lhs.Type != binary.Type || binary.Rhs.Type != binary.Type)
      return ValueCongruence.Unknown;
    var left = this._Mathematical(binary.Lhs, depth);
    var right = this._Mathematical(binary.Rhs, depth);
    var result = binary.Op switch {
      IrBinaryOp.Add => left.Add(right),
      IrBinaryOp.Sub => left.Subtract(right),
      _ => left.Multiply(right),
    };
    if (result.Modulus.IsZero)
      return _WrapMathematical(result, binary.Type);
    if (result.Modulus.IsOne)
      return result;
    // Reducing by the gcd with 2^width is sound even when the interval is unknown.
    return result.Modulus <= (BigInteger.One << binary.Type.Bits) && this._CannotWrap(binary)
      ? result : _WrapMathematical(result, binary.Type);
  }

  private bool _CannotWrap(IrBinary binary) {
    // ValueRange is long-based and cannot represent the whole unsigned 64-bit domain.
    if (binary.Type is { Bits: 64, IsUnsigned: true } || this._ranges is null || binary.Parent is not { } block)
      return false;
    var left = this._MathematicalRange(binary.Lhs, block);
    var right = this._MathematicalRange(binary.Rhs, block);
    if (!_FitsMathematical(left, binary.Type) || !_FitsMathematical(right, binary.Type))
      return false;
    var result = binary.Op switch {
      IrBinaryOp.Add => left.Add(right),
      IrBinaryOp.Sub => left.Subtract(right),
      _ => left.Multiply(right),
    };
    return _FitsMathematical(result, binary.Type);
  }

  private ValueCongruence _MathematicalCast(IrCast cast, int depth) {
    var source = cast.Value.Type;
    if (!ReducedIntegerFacts.Supports(source))
      return ValueCongruence.Unknown;
    var fact = this._Mathematical(cast.Value, depth);
    if (fact.Modulus.IsOne)
      return fact;
    return cast.Op switch {
      IrCastOp.SExt when source.Signed && !source.IsBool && cast.Type.Signed && cast.Type.Bits > source.Bits => fact,
      IrCastOp.ZExt when (source.IsUnsigned || source.IsBool) && cast.Type.Bits > source.Bits => fact,
      IrCastOp.Trunc when cast.Type.Bits < source.Bits
        => !fact.Modulus.IsZero && source is not { Bits: 64, IsUnsigned: true } && cast.Parent is { } block
          && _FitsMathematical(this._MathematicalRange(cast.Value, block), cast.Type)
          ? fact : _WrapMathematical(fact, cast.Type),
      IrCastOp.BitCast when source == cast.Type => fact,
      IrCastOp.BitCast when source.SameStorage(cast.Type) => _WrapMathematical(fact, cast.Type),
      _ => ValueCongruence.Unknown,
    };
  }

  private ValueCongruence _MathematicalJoin(IrType type, IEnumerable<IrValue> values, int depth) {
    ValueCongruence? result = null;
    foreach (var value in values) {
      if (value.Type != type)
        return ValueCongruence.Unknown;
      var next = this._Mathematical(value, depth);
      result = result is { } current ? current.Join(next) : next;
      if (result.Value.Modulus.IsOne)
        break;
    }
    return result ?? ValueCongruence.Unknown;
  }

  private ValueRange _MathematicalRange(IrValue value, IrBasicBlock block) {
    if (value is IrConstantInt constant) {
      var integer = _Interpret(constant.ZeroExtended, constant.Type);
      return integer >= long.MinValue && integer <= long.MaxValue ? ValueRange.Of((long)integer) : ValueRange.Top;
    }
    return this._ranges?.RangeAt(value, block) ?? ValueRange.Top;
  }

  private static ValueCongruence _WrapMathematical(ValueCongruence congruence, IrType type)
    => congruence.Modulus.IsZero
      ? ValueCongruence.Exact(_Interpret(congruence.Residue, type))
      : new(BigInteger.GreatestCommonDivisor(congruence.Modulus, BigInteger.One << type.Bits), congruence.Residue);

  private static bool _FitsMathematical(ValueRange range, IrType type) {
    if (range.IsTop || range.IsEmpty)
      return false;
    var signed = type.Signed && !type.IsBool;
    var limit = BigInteger.One << (signed ? type.Bits - 1 : type.Bits);
    return range.Lo >= (signed ? -limit : BigInteger.Zero) && range.Hi < limit;
  }

  private static BigInteger _Interpret(BigInteger value, IrType type) {
    var modulus = BigInteger.One << type.Bits;
    var bits = (value % modulus + modulus) % modulus;
    return type.Signed && !type.IsBool && bits >= (modulus >> 1) ? bits - modulus : bits;
  }

  private static KnownBits _Combine(KnownBits left, KnownBits right)
    => left.Width == right.Width ? new(left.Width, left.Zero | right.Zero, left.One | right.One) : left;
}
