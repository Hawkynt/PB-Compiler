using System.Text;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Shared string-value domain over owned SSA handles. A value with another reader may have been
/// consumed or escaped, so it is deliberately unknown. Recursive definitions and very deep
/// expressions lose precision rather than relying on an unfinished optimistic fixpoint.
/// </summary>
public sealed class IrStringFactAnalysis {
  private const int _MAX_DEPTH = 32;
  private readonly IrRangeAnalysis? _ranges;
  private readonly bool _enabled;
  private readonly Dictionary<IrValue, IrStringFacts> _cache = new(ReferenceEqualityComparer.Instance);

  internal IrStringFactAnalysis(IrFunction function, IrRangeAnalysis? ranges) {
    this._ranges = ranges;
    this._enabled = !function.HasErrorHandler && !function.HasInlineAsm;
  }

  /// <summary>Facts for an owned handle at its sole observation, or unknown if ownership is unclear.</summary>
  public IrStringFacts For(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    return this._enabled ? this.Evaluate(value, _MAX_DEPTH) : IrStringFacts.Unknown;
  }

  private IrStringFacts Evaluate(IrValue value, int depth) {
    if (value is IrNullPtr)
      return IrStringFacts.Empty;
    if (depth <= 0 || !value.Type.IsPointer || value.Users.Count > 1)
      return IrStringFacts.Unknown;
    if (this._cache.TryGetValue(value, out var cached))
      return cached;
    var facts = value switch {
      IrCall { Callee: IrFunction { IsDeclaration: true } callee } call
        => this.EvaluateCall(call, callee.Name, depth - 1),
      IrPhi phi when phi.Operands.Count > 0 => this.JoinPhi(phi, depth - 1),
      IrSelect select => this.Evaluate(select.IfTrue, depth - 1).Join(this.Evaluate(select.IfFalse, depth - 1)),
      _ => IrStringFacts.Unknown,
    };
    this._cache[value] = facts;
    return facts;
  }

  private IrStringFacts JoinPhi(IrPhi phi, int depth) {
    var result = this.Evaluate(phi.GetOperand(0), depth);
    for (var i = 1; i < phi.Operands.Count; ++i)
      result = result.Join(this.Evaluate(phi.GetOperand(i), depth));
    return result;
  }

  private IrStringFacts EvaluateCall(IrCall call, string name, int depth) => (name, call.ArgCount) switch {
    ("rt_str_const", 2) when call.GetOperand(1) is IrGlobalVariable { Bytes: { } bytes }
      && call.GetOperand(2) is IrConstantInt count && count.Value == bytes.Length
      && bytes.Length <= short.MaxValue => IrStringFacts.Literal(Encoding.Latin1.GetString(bytes)),
    ("rt_str_dup", 1) => this.Evaluate(call.GetOperand(1), depth),
    ("rt_str_space", 1) => this.Fill(call, ' '),
    ("rt_str_string", 2) => this.Fill(call, ByteValue(call.GetOperand(2))),
    ("rt_str_chr", 1) => ByteValue(call.GetOperand(1)) is { } ch
      ? IrStringFacts.Literal(new string(ch, 1)) : new(ValueRange.Of(1), "", ""),
    ("rt_str_concat", 2) => Concat(this.Evaluate(call.GetOperand(1), depth),
      this.Evaluate(call.GetOperand(2), depth)),
    ("rt_str_left", 2) => this.Slice(call, depth, fromEnd: false),
    ("rt_str_right", 2) => this.Slice(call, depth, fromEnd: true),
    ("rt_str_mid", 3) => this.Mid(call, depth),
    _ => IrStringFacts.Unknown,
  };

  private static char? ByteValue(IrValue value) => value is IrConstantInt c ? (char)unchecked((byte)c.Value) : null;

  // The DOS ABI passes counts in signed words. Refuse values which could be truncated differently
  // on flat targets; this is a target-independent analysis.
  private ValueRange? Count(IrCall call, int operand) {
    var value = call.GetOperand(operand);
    var range = value is IrConstantInt constant ? ValueRange.Of(constant.Value)
      : call.Parent is { } block ? this._ranges?.RangeAt(value, block) : null;
    return range is { IsEmpty: false, Lo: >= 0, Hi: <= short.MaxValue } ? range : null;
  }

  private IrStringFacts Fill(IrCall call, char? character) {
    if (this.Count(call, 1) is not { } count)
      return IrStringFacts.Unknown;
    var known = character is { } ch ? new string(ch, (int)count.Lo) : "";
    return new(count, known, known);
  }

  private static long SaturatingAdd(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

  private static IrStringFacts Concat(IrStringFacts left, IrStringFacts right) {
    var length = new ValueRange(SaturatingAdd(left.Length.Lo, right.Length.Lo),
      SaturatingAdd(left.Length.Hi, right.Length.Hi));
    var prefix = left.ExactBytes is not null ? left.KnownPrefix + right.KnownPrefix : left.KnownPrefix;
    var suffix = right.ExactBytes is not null ? left.KnownSuffix + right.KnownSuffix : right.KnownSuffix;
    // Keep repeated concatenations bounded even for a flat target with very large strings.
    if (prefix.Length > short.MaxValue)
      prefix = prefix[..short.MaxValue];
    if (suffix.Length > short.MaxValue)
      suffix = suffix[^short.MaxValue..];
    return new(length, prefix, suffix);
  }

  private IrStringFacts Slice(IrCall call, int depth, bool fromEnd) {
    if (this.Count(call, 2) is not { } count)
      return IrStringFacts.Unknown;
    var source = this.Evaluate(call.GetOperand(1), depth);
    var length = new ValueRange(Math.Min(source.Length.Lo, count.Lo), Math.Min(source.Length.Hi, count.Hi));
    if (length.Hi == 0)
      return IrStringFacts.Empty;
    if (count.Lo >= source.Length.Hi)
      return source;
    if (fromEnd) {
      var suffix = source.KnownSuffix[^Math.Min(source.KnownSuffix.Length, (int)length.Lo)..];
      return new(length, length.Lo == length.Hi && suffix.Length == length.Lo ? suffix : "", suffix);
    }
    var prefix = source.KnownPrefix[..Math.Min(source.KnownPrefix.Length, (int)length.Lo)];
    return new(length, prefix, length.Lo == length.Hi && prefix.Length == length.Lo ? prefix : "");
  }

  private IrStringFacts Mid(IrCall call, int depth) {
    if (call.GetOperand(2) is not IrConstantInt { Value: >= 1 and <= short.MaxValue } start
        || this.Count(call, 3) is not { } count)
      return IrStringFacts.Unknown;
    var source = this.Evaluate(call.GetOperand(1), depth);
    var offset = (int)start.Value - 1;
    var length = new ValueRange(Math.Min(Math.Max(0, source.Length.Lo - offset), count.Lo),
      Math.Min(Math.Max(0, source.Length.Hi - offset), count.Hi));
    if (length.Hi == 0)
      return IrStringFacts.Empty;
    var prefix = offset < source.KnownPrefix.Length
      ? source.KnownPrefix.Substring(offset, Math.Min(source.KnownPrefix.Length - offset, (int)length.Lo)) : "";
    return new(length, prefix, length.Lo == length.Hi && prefix.Length == length.Lo ? prefix : "");
  }
}
