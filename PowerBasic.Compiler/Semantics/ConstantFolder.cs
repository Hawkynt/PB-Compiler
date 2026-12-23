using System.Numerics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Semantics;

/// <summary>
/// A folded compile-time constant: integral, floating or string. An integer outside QUAD's range (a
/// pb36 wide constant) is carried exactly in <see cref="Wide"/>, with <see cref="Integer"/> null.
/// </summary>
public readonly record struct ConstantValue(long? Integer, double? Float, string? Text, BigInteger? Wide = null) {
  public static ConstantValue Of(long value) => new(value, null, null);
  public static ConstantValue Of(double value) => new(null, value, null);
  public static ConstantValue Of(string value) => new(null, null, value);

  /// <summary>An exact integer: a <see cref="long"/> when it fits one, otherwise a wide constant.</summary>
  public static ConstantValue Of(BigInteger value)
    => value >= long.MinValue && value <= long.MaxValue ? Of((long)value) : new(null, null, null, value);

  public bool IsNumeric => this.Text == null;
  public bool IsWide => this.Wide != null;
  public double AsFloat => this.Integer ?? (this.Wide is { } wide ? (double)wide : this.Float ?? 0);

  /// <summary>The value as a QUAD: a wide constant keeps its low 64 bits, a float rounds half to even.</summary>
  public long AsInteger => this.Integer
    ?? (this.Wide is { } wide
      ? unchecked((long)(ulong)(wide & ulong.MaxValue))
      : (long)Math.Round(this.Float ?? 0, MidpointRounding.ToEven));

  /// <summary>The exact integer value, or null for a float or a string.</summary>
  public BigInteger? AsExactInteger => this.Integer is { } narrow ? narrow : this.Wide;
}

/// <summary>
/// Evaluates constant expressions at compile time: equate definitions, array
/// bounds, CASE ranges, DATA limits. Equates resolve through the supplied table.
/// </summary>
/// <remarks>
/// A pb36 wide literal, or an operation with a wide constant on either side, folds exactly in
/// <see cref="BigInteger"/>. With <paramref name="exactIntegers"/> (pb36) an integer <c>+ - *</c> or
/// negation whose result leaves QUAD's range also becomes a wide constant; without it the result
/// wraps at 64 bits, as it always has for the older dialects.
/// </remarks>
public sealed class ConstantFolder(IReadOnlyDictionary<string, ConstantValue> equates, IReadOnlyDictionary<string, long>? enumMembers = null,
    Func<Expression, ConstantValue?>? resolve = null, bool exactIntegers = false) {

  private static readonly IReadOnlyDictionary<string, ConstantValue> _empty = new Dictionary<string, ConstantValue>();

  public ConstantFolder() : this(_empty) { }

  /// <summary>Whether an integer result that leaves QUAD's range is kept exactly (pb36).</summary>
  public bool ExactIntegers { get; } = exactIntegers;

  /// <summary>Folds <paramref name="expression"/>; null when it is not compile-time constant.</summary>
  public ConstantValue? TryFold(Expression expression) {
    if (StackGuard.IsShort)
      return StackGuard.RunOnFreshStack(() => this.TryFold(expression));
    switch (expression) {
      case IntegerLiteralExpr i:
        return ConstantValue.Of(i.Value);

      case WideIntegerLiteralExpr wide:
        return ConstantValue.Of(wide.Value);

      case FloatLiteralExpr f:
        return ConstantValue.Of(f.Value);

      case StringLiteralExpr s:
        return ConstantValue.Of(s.Value);

      case NamedConstantExpr c:
        return equates.TryGetValue(c.Name, out var known) ? known : null;

      case NameExpr n when enumMembers is { } e && e.TryGetValue(n.Name, out var enumValue):
        return ConstantValue.Of(enumValue); // a bare PB 3.6 ENUM member is a compile-time constant

      case UnaryExpr u: {
        if (this.TryFold(u.Operand) is not { } operand)
          return null;
        return u.Op switch {
          UnaryOp.Negate when operand.Wide is { } w => ConstantValue.Of(-w),
          UnaryOp.Not when operand.Wide is { } w => ConstantValue.Of(~w),
          UnaryOp.Negate when operand.Integer is long.MinValue && this.ExactIntegers => ConstantValue.Of(-(BigInteger)long.MinValue),
          UnaryOp.Negate when operand.Integer is { } i => ConstantValue.Of(-i),
          UnaryOp.Negate when operand.Float is { } d => ConstantValue.Of(-d),
          UnaryOp.Not when operand.Integer is { } i => ConstantValue.Of(~i),
          _ => null,
        };
      }

      case BinaryExpr b:
        return this.FoldBinary(b);

      case IfExpr t:
        // PB 3.6 ternary with a compile-time-constant condition folds to the taken
        // branch only (the other branch is never evaluated - short-circuit preserved).
        if (this.TryFold(t.Condition) is not { Integer: { } cond })
          return null;
        return cond != 0 ? this.TryFold(t.WhenTrue) : this.TryFold(t.WhenFalse);

      default:
        // a caller-supplied resolver folds what the surface tree alone cannot
        // (e.g. bind-time-desugared reflection calls recorded in the semantic model)
        return resolve?.Invoke(expression);
    }
  }

  private ConstantValue? FoldBinary(BinaryExpr b) {
    if (this.TryFold(b.Left) is not { } left || this.TryFold(b.Right) is not { } right)
      return null;

    // string folding: concat and comparisons only
    if (left.Text is { } lt && right.Text is { } rt)
      return b.Op switch {
        // a join past the longest string is runtime error 15; it stays a runtime concatenation
        BinaryOp.Add or BinaryOp.Concat when lt.Length + rt.Length > Lexer.MaxStringLength => null,
        BinaryOp.Add or BinaryOp.Concat => ConstantValue.Of(lt + rt),
        BinaryOp.Equal => Bool(string.CompareOrdinal(lt, rt) == 0),
        BinaryOp.NotEqual => Bool(string.CompareOrdinal(lt, rt) != 0),
        BinaryOp.Less => Bool(string.CompareOrdinal(lt, rt) < 0),
        BinaryOp.Greater => Bool(string.CompareOrdinal(lt, rt) > 0),
        BinaryOp.LessEqual => Bool(string.CompareOrdinal(lt, rt) <= 0),
        BinaryOp.GreaterEqual => Bool(string.CompareOrdinal(lt, rt) >= 0),
        _ => null,
      };

    if (!left.IsNumeric || !right.IsNumeric)
      return null;

    // a wide constant: exact unless the operator, or a float on the other side, makes it floating
    if (left.IsWide || right.IsWide)
      return left.AsExactInteger is { } wl && right.AsExactInteger is { } wr && b.Op is not (BinaryOp.Divide or BinaryOp.Power)
        ? FoldExact(b.Op, wl, wr, wideOperand: true)
        : FoldFloat(b.Op, left.AsFloat, right.AsFloat);

    // integral stays integral except for / and ^
    if (left.Integer is { } li && right.Integer is { } ri) {
      if (this.ExactIntegers && b.Op is BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply)
        return FoldExact(b.Op, li, ri, wideOperand: false);
      if (FoldInteger(b.Op, li, ri, out var folded))
        return folded;
    }
    return FoldFloat(b.Op, left.AsFloat, right.AsFloat);
  }

  /// <summary>Integer operands within QUAD, folded at 64 bits (wrapping); false for an operator folded as floats.</summary>
  private static bool FoldInteger(BinaryOp op, long li, long ri, out ConstantValue? folded) {
    folded = op switch {
      BinaryOp.Add => ConstantValue.Of(li + ri),
      BinaryOp.Subtract => ConstantValue.Of(li - ri),
      BinaryOp.Multiply => ConstantValue.Of(li * ri),
      BinaryOp.IntegerDivide => ri == 0 ? null : ConstantValue.Of(li / ri),
      BinaryOp.Modulo => ri == 0 ? null : ConstantValue.Of(li % ri),
      BinaryOp.And => ConstantValue.Of(li & ri),
      BinaryOp.Or => ConstantValue.Of(li | ri),
      BinaryOp.Xor => ConstantValue.Of(li ^ ri),
      // shift-left is width/sign-independent in its low bits (the emitter wraps the
      // result to the bound type). Right shifts and rotates depend on the operand's
      // width and signedness, which this (type-less) folder does not know - they
      // stay runtime so the codegen does them at the correct width.
      BinaryOp.ShiftLeft when ri is >= 0 and < 64 => ConstantValue.Of(li << (int)ri),
      BinaryOp.Eqv => ConstantValue.Of(~(li ^ ri)),
      BinaryOp.Imp => ConstantValue.Of(~li | ri),
      BinaryOp.Equal => Bool(li == ri),
      BinaryOp.NotEqual => Bool(li != ri),
      BinaryOp.Less => Bool(li < ri),
      BinaryOp.Greater => Bool(li > ri),
      BinaryOp.LessEqual => Bool(li <= ri),
      BinaryOp.GreaterEqual => Bool(li >= ri),
      _ => (ConstantValue?)null,
    };
    return folded != null || op is BinaryOp.IntegerDivide or BinaryOp.Modulo;
  }

  /// <summary>
  /// Exact integer folding in <see cref="BigInteger"/>: a wide operand on either side, or a pb36
  /// <c>+ - *</c> whose result may leave QUAD. Division truncates toward zero and MOD takes the
  /// dividend's sign, as at run time; the bitwise operators work on the infinite two's-complement
  /// pattern, which is what a sign-extended operand of any width has. A shift folds only for a wide
  /// left operand, whose type sets no narrower width for the result to wrap to.
  /// </summary>
  private static ConstantValue? FoldExact(BinaryOp op, BigInteger l, BigInteger r, bool wideOperand) => op switch {
    BinaryOp.Add => ConstantValue.Of(l + r),
    BinaryOp.Subtract => ConstantValue.Of(l - r),
    BinaryOp.Multiply => ConstantValue.Of(l * r),
    BinaryOp.IntegerDivide => r.IsZero ? null : ConstantValue.Of(BigInteger.Divide(l, r)),
    BinaryOp.Modulo => r.IsZero ? null : ConstantValue.Of(BigInteger.Remainder(l, r)),
    BinaryOp.And => ConstantValue.Of(l & r),
    BinaryOp.Or => ConstantValue.Of(l | r),
    BinaryOp.Xor => ConstantValue.Of(l ^ r),
    BinaryOp.Eqv => ConstantValue.Of(~(l ^ r)),
    BinaryOp.Imp => ConstantValue.Of(~l | r),
    BinaryOp.ShiftLeft when wideOperand && r >= 0 && r < 512 => ConstantValue.Of(l << (int)r),
    BinaryOp.Equal => Bool(l == r),
    BinaryOp.NotEqual => Bool(l != r),
    BinaryOp.Less => Bool(l < r),
    BinaryOp.Greater => Bool(l > r),
    BinaryOp.LessEqual => Bool(l <= r),
    BinaryOp.GreaterEqual => Bool(l >= r),
    _ => null,
  };

  private static ConstantValue? FoldFloat(BinaryOp op, double l, double r) => op switch {
    BinaryOp.Add => ConstantValue.Of(l + r),
    BinaryOp.Subtract => ConstantValue.Of(l - r),
    BinaryOp.Multiply => ConstantValue.Of(l * r),
    BinaryOp.Divide => r == 0 ? null : ConstantValue.Of(l / r),
    BinaryOp.IntegerDivide => r == 0 ? null : ConstantValue.Of((long)l / (long)r),
    BinaryOp.Modulo => r == 0 ? null : ConstantValue.Of((long)l % (long)r),
    BinaryOp.Power => ConstantValue.Of(Math.Pow(l, r)),
    BinaryOp.Equal => Bool(l == r),
    BinaryOp.NotEqual => Bool(l != r),
    BinaryOp.Less => Bool(l < r),
    BinaryOp.Greater => Bool(l > r),
    BinaryOp.LessEqual => Bool(l <= r),
    BinaryOp.GreaterEqual => Bool(l >= r),
    _ => null,
  };

  /// <summary>BASIC truth: TRUE is -1, FALSE is 0.</summary>
  private static ConstantValue Bool(bool value) => ConstantValue.Of(value ? -1L : 0L);
}
