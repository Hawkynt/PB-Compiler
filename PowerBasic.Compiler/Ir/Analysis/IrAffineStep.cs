using System.Numerics;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Proves a constant scale between invariant integer step expressions in the ring modulo 2^width.
/// An unsupported invariant subexpression is an opaque SSA atom, not an assumed constant.
/// </summary>
internal static class IrAffineStep {

  private const int _MAX_DEPTH = 8;

  /// <summary>Finds a scale for which candidate == scale * leader for every assignment of the atoms.</summary>
  internal static bool TryScale(IrValue leader, IrValue candidate, out long scale) {
    scale = 0;
    var type = leader.Type;
    if (!type.IsInteger || type.Bits is < 1 or > 64 || !Equals(type, candidate.Type))
      return false;

    var mask = _Mask(type.Bits);
    // A private identity represents the constant term; other keys are actual SSA values.
    var constant = new IrConstantInt(type, 1);
    var left = new Dictionary<IrValue, ulong>(ReferenceEqualityComparer.Instance);
    var right = new Dictionary<IrValue, ulong>(ReferenceEqualityComparer.Instance);
    if (!_Accumulate(leader, 1, constant, mask, left, _MAX_DEPTH)
        || !_Accumulate(candidate, 1, constant, mask, right, _MAX_DEPTH))
      return false;

    if (_Matches(left, right, 1, mask)) {
      scale = 1;
      return true;
    }

    // The coefficient with the fewest trailing zero bits imposes the strongest congruence.
    // Solving it leaves only the high bits of the scale undetermined; those cannot affect
    // any other coefficient. Check all of them before accepting the solution.
    if (left.Count == 0)
      return false;
    var pivot = left.MinBy(pair => BitOperations.TrailingZeroCount(pair.Value));
    var shift = BitOperations.TrailingZeroCount(pivot.Value);
    var target = right.GetValueOrDefault(pivot.Key);
    if ((target & _Mask(shift)) != 0)
      return false;

    var reducedBits = type.Bits - shift;
    var odd = pivot.Value >> shift;
    var inverse = 1UL;
    // Newton lifting doubles the number of correct low bits on every iteration.
    for (var i = 0; i < 6; ++i)
      inverse = unchecked(inverse * (2 - odd * inverse));
    var residue = unchecked((target >> shift) * inverse) & _Mask(reducedBits);
    if (!_Matches(left, right, residue, mask))
      return false;

    // Prefer the short signed representative of the solution class for reconstruction.
    var sign = 1UL << (reducedBits - 1);
    scale = unchecked((long)((residue ^ sign) - sign));
    return true;
  }

  private static ulong _Mask(int bits) => bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;

  private static bool _Matches(Dictionary<IrValue, ulong> left, Dictionary<IrValue, ulong> right,
      ulong scale, ulong mask) {
    foreach (var (atom, coefficient) in left)
      if ((unchecked(coefficient * scale) & mask) != right.GetValueOrDefault(atom))
        return false;
    return right.Keys.All(left.ContainsKey);
  }

  private static bool _Accumulate(IrValue value, ulong factor, IrConstantInt constant, ulong mask,
      Dictionary<IrValue, ulong> terms, int depth) {
    factor &= mask;
    if (factor == 0)
      return true;
    if (value is IrUndef)
      return false;
    if (value is IrConstantInt number && Equals(number.Type, constant.Type)) {
      _AddTerm(constant, unchecked(number.ZeroExtended * factor), mask, terms);
      return true;
    }

    if (depth > 0 && value is IrBinary binary && Equals(binary.Type, constant.Type)
        && Equals(binary.Lhs.Type, constant.Type) && Equals(binary.Rhs.Type, constant.Type)) {
      switch (binary.Op) {
        case IrBinaryOp.Add:
        case IrBinaryOp.Sub:
          var rightFactor = binary.Op == IrBinaryOp.Sub ? unchecked(0UL - factor) : factor;
          return _Accumulate(binary.Lhs, factor, constant, mask, terms, depth - 1)
            && _Accumulate(binary.Rhs, rightFactor, constant, mask, terms, depth - 1);
        case IrBinaryOp.Mul when binary.Lhs is IrConstantInt left:
          return _Accumulate(binary.Rhs, unchecked(factor * left.ZeroExtended), constant, mask, terms, depth - 1);
        case IrBinaryOp.Mul when binary.Rhs is IrConstantInt right:
          return _Accumulate(binary.Lhs, unchecked(factor * right.ZeroExtended), constant, mask, terms, depth - 1);
        case IrBinaryOp.Shl when binary.Rhs is IrConstantInt count && count.ZeroExtended < (ulong)constant.Type.Bits:
          return _Accumulate(binary.Lhs, factor << (int)count.ZeroExtended, constant, mask, terms, depth - 1);
      }
    }

    _AddTerm(value, factor, mask, terms);
    return true;
  }

  private static void _AddTerm(IrValue atom, ulong factor, ulong mask, Dictionary<IrValue, ulong> terms) {
    var sum = unchecked(terms.GetValueOrDefault(atom) + factor) & mask;
    if (sum == 0)
      terms.Remove(atom);
    else
      terms[atom] = sum;
  }
}
