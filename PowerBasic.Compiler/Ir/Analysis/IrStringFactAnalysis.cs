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
  private readonly IrMemorySsa? _memory;
  private readonly bool _enabled;
  private readonly Dictionary<IrValue, IrStringFacts> _cache = new(ReferenceEqualityComparer.Instance);

  internal IrStringFactAnalysis(IrFunction function, IrRangeAnalysis? ranges, IrMemorySsa? memory = null) {
    this._ranges = ranges;
    this._memory = memory;
    this._enabled = !function.HasErrorHandler && !function.HasInlineAsm;
  }

  /// <summary>Facts for an owned handle at its sole observation, or unknown if ownership is unclear.</summary>
  public IrStringFacts For(IrValue value) {
    ArgumentNullException.ThrowIfNull(value);
    return this._enabled ? this.Evaluate(value, _MAX_DEPTH) : IrStringFacts.Unknown;
  }

  /// <summary>
  /// String facts immediately before a runtime observation. A previous borrowed LEN can refine
  /// the length only if it dominates the observation and no intervening memory definition can
  /// have changed the handle. Integer branch refinement supplies the bound, not a second CFG solver.
  /// </summary>
  public IrStringFacts At(IrValue value, IrCall observation) {
    ArgumentNullException.ThrowIfNull(value);
    ArgumentNullException.ThrowIfNull(observation);
    return this._enabled ? this.At(value, observation, _MAX_DEPTH) : IrStringFacts.Unknown;
  }

  private IrStringFacts At(IrValue value, IrCall observation, int depth) {
    var facts = this.Evaluate(value, depth);
    if (depth <= 0 || !value.Type.IsPointer || this._ranges is not { } ranges
        || observation.Parent is not { } block
        || this._memory?.AccessFor(observation) is not { } use
        || !value.Users.Contains(observation))
      return facts;

    // The guard itself must borrow, and other uses must not consume or expose the handle.
    // In particular a LEN that consumed a temporary cannot prove anything about a later handle.
    if (value.Users.Any(user => !ReferenceEquals(user, observation) && user is not IrCall {
          Callee: IrFunction { IsDeclaration: true, Name: "rt_str_len_borrow" or "rt_str_dup" }, ArgCount: 1 }))
      return facts;

    if (value is IrLoad load && this._memory.AccessFor(load) is { } read
        && ReferenceEquals(read.DefiningAccess, use.DefiningAccess))
      facts = this.StoredHandle(load, read.DefiningAccess, depth - 1);

    foreach (var reader in this.LengthReaders(value, use.DefiningAccess)) {
      if (ReferenceEquals(reader, observation)
          || reader.Callee is not IrFunction { IsDeclaration: true, Name: "rt_str_len_borrow" }
          || reader.ArgCount != 1 || !reader.Type.Equals(IrType.I32)
          || reader.Parent is not { } from || ReferenceEquals(from, block)
          || !ranges.Dominators.Dominates(from, block)
          || this._memory.AccessFor(reader) is not { } measured
          || !ReferenceEquals(use.DefiningAccess, measured.DefiningAccess))
        continue;

      var global = ranges.RangeOf(reader);
      var guarded = ranges.RangeAt(reader, block);
      if (guarded.IsEmpty)
        continue;
      // Do not turn the legacy DOS LEN result cap into an unconditional bound for flat runtimes.
      var proven = new ValueRange(guarded.Lo > global.Lo ? Math.Max(0, guarded.Lo) : 0,
        guarded.Hi < global.Hi ? guarded.Hi : long.MaxValue);
      var refined = facts.Length.Meet(proven);
      if (!refined.IsEmpty)
        facts = facts.RefineLength(refined);
    }
    return facts;
  }

  private IEnumerable<IrCall> LengthReaders(IrValue value, IrMemoryAccess version) {
    foreach (var reader in value.Users.OfType<IrCall>())
      yield return reader;
    // Separate loads of the same stable cell also read the same handle if memory has not changed.
    if (value is not IrLoad { Pointer: IrAlloca or IrGlobalVariable } load
        || this._memory?.AccessFor(load) is not { } access || !ReferenceEquals(access.DefiningAccess, version))
      yield break;
    foreach (var other in load.Pointer.Users.OfType<IrLoad>()) {
      if (ReferenceEquals(other, load) || !other.Type.Equals(load.Type)
          || this._memory.AccessFor(other) is not { } otherRead
          || !ReferenceEquals(otherRead.DefiningAccess, version))
        continue;
      foreach (var reader in other.Users.OfType<IrCall>())
        yield return reader;
    }
  }

  private IrStringFacts StoredHandle(IrLoad load, IrMemoryAccess access, int depth) {
    if (depth <= 0 || load.IsDeviceRead
        || load.Pointer is not (IrAlloca or IrGlobalVariable)
        || access is not IrMemoryDef { Instruction: IrStore store }
        || !ReferenceEquals(store.Pointer, load.Pointer) || !store.Value.Type.Equals(load.Type))
      return IrStringFacts.Unknown;
    // The store is the actual reaching definition, not an earlier value of this variable.
    // The producer has not escaped through another use, and the observation's memory version
    // matches the load's; otherwise a mutation/free through an alias would invalidate the bytes.
    return this.Evaluate(store.Value, depth - 1);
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
    ("rt_str_dup", 1) => this.At(call.GetOperand(1), call, depth),
    ("rt_str_space", 1) => this.Fill(call, ' '),
    ("rt_str_string", 2) => this.Fill(call, ByteValue(call.GetOperand(2))),
    ("rt_str_chr", 1) => ByteValue(call.GetOperand(1)) is { } ch
      ? IrStringFacts.Literal(new string(ch, 1)) : new(ValueRange.Of(1), "", ""),
    ("rt_str_concat", 2) => Concat(this.At(call.GetOperand(1), call, depth),
      this.At(call.GetOperand(2), call, depth)),
    ("rt_str_left", 2) => this.Slice(call, depth, fromEnd: false),
    ("rt_str_right", 2) => this.Slice(call, depth, fromEnd: true),
    ("rt_str_mid", 3) => this.Mid(call, depth),
    ("rt_str_mid2", 2) => this.Mid(call, depth),
    ("rt_str_mid_assign", 4) => this.MidAssign(call, depth),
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
    var positions = left.Positions();
    if (left.ExactLength is { } offset)
      positions = positions.Concat(right.Positions().Where(pair => pair.Key <= long.MaxValue - offset)
        .Select(pair => new KeyValuePair<long, byte>(offset + pair.Key, pair.Value)));
    return IrStringFacts.WithPositions(length, prefix, suffix, positions);
  }

  private IrStringFacts Slice(IrCall call, int depth, bool fromEnd) {
    if (this.Count(call, 2) is not { } count)
      return IrStringFacts.Unknown;
    var source = this.At(call.GetOperand(1), call, depth);
    var length = new ValueRange(Math.Min(source.Length.Lo, count.Lo), Math.Min(source.Length.Hi, count.Hi));
    if (length.Hi == 0)
      return IrStringFacts.Empty;
    if (count.Lo >= source.Length.Hi)
      return source;
    if (fromEnd) {
      var suffix = source.KnownSuffix[^Math.Min(source.KnownSuffix.Length, (int)length.Lo)..];
      if (source.ExactLength is { } total && length.Lo == length.Hi)
        return SubstringFacts(source, length, total - length.Lo, suffix);
      return new(length, length.Lo == length.Hi && suffix.Length == length.Lo ? suffix : "", suffix);
    }
    return SubstringFacts(source, length, 0, "");
  }

  private IrStringFacts Mid(IrCall call, int depth) {
    var index = call.GetOperand(2);
    var starts = index is IrConstantInt constant ? ValueRange.Of(constant.Value)
      : call.ArgCount == 2 && call.Parent is { } block ? this._ranges?.RangeAt(index, block) : null;
    if (starts is not { IsEmpty: false, Lo: >= short.MinValue, Hi: <= short.MaxValue } range)
      return IrStringFacts.Unknown;
    var source = this.At(call.GetOperand(1), call, depth);
    if (call.ArgCount == 2 && range.Lo > source.Length.Hi)
      return IrStringFacts.Empty;
    // Nonconstant positions only prove an empty suffix here; other slices still need exact indices.
    if (index is not IrConstantInt start)
      return IrStringFacts.Unknown;
    var requested = call.ArgCount == 3 ? this.Count(call, 3)
      : source.Length.Hi <= short.MaxValue ? ValueRange.Of(short.MaxValue) : (ValueRange?)null;
    if (requested is not { } count)
      return IrStringFacts.Unknown;
    var offset = Math.Max(0, (int)start.Value - 1);
    var length = new ValueRange(Math.Min(Math.Max(0, source.Length.Lo - offset), count.Lo),
      Math.Min(Math.Max(0, source.Length.Hi - offset), count.Hi));
    if (length.Hi == 0)
      return IrStringFacts.Empty;
    return SubstringFacts(source, length, offset, "");
  }

  private static IrStringFacts SubstringFacts(IrStringFacts source, ValueRange length, long offset, string suffix) {
    // Materialize only the guaranteed leading bytes. An isolated known interior byte can now
    // become the entire prefix (and exact contents) of a one-character MID$.
    var prefix = new StringBuilder();
    for (var i = 0L; i < length.Lo && i < short.MaxValue && offset <= long.MaxValue - i; ++i) {
      if (source.KnownByteAt(offset + i) is not { } value)
        break;
      prefix.Append((char)value);
    }
    var known = prefix.ToString();
    if (length.Lo == length.Hi && known.Length == length.Lo)
      return IrStringFacts.Literal(known);
    var positions = source.Positions().Where(pair => pair.Key >= offset)
      .Select(pair => new KeyValuePair<long, byte>(pair.Key - offset, pair.Value));
    return IrStringFacts.WithPositions(length, known, suffix, positions);
  }

  private IrStringFacts MidAssign(IrCall call, int depth) {
    var target = this.At(call.GetOperand(1), call, depth);
    // All implementations preserve length, but clipping means successful execution alone proves
    // neither a non-empty target nor that the requested range fitted.
    if (target.IsEmpty)
      return IrStringFacts.Empty;
    if (call.GetOperand(2) is not IrConstantInt { Value: >= short.MinValue and <= short.MaxValue } start
        || call.GetOperand(3) is not IrConstantInt { Value: >= -1 and <= short.MaxValue } limit)
      return new(target.Length, "", "");

    var source = this.At(call.GetOperand(4), call, depth);
    var offset = Math.Max(0, (int)start.Value - 1);
    var count = limit.Value == -1 ? int.MaxValue : (int)limit.Value;
    if (count == 0 || source.IsEmpty || target.Length.Hi <= offset)
      return target;

    if (target.ExactBytes is { } before && source.ExactBytes is { } replacement) {
      var written = Math.Min(Math.Min(before.Length - offset, replacement.Length), count);
      return IrStringFacts.Literal(before[..offset] + replacement[..written] + before[(offset + written)..]);
    }

    var prefix = target.KnownPrefix[..Math.Min(offset, target.KnownPrefix.Length)];
    if (prefix.Length == offset) {
      var guaranteed = Math.Min(Math.Min(Math.Max(0, target.Length.Lo - offset), source.KnownPrefix.Length), count);
      prefix += source.KnownPrefix[..(int)guaranteed];
    }
    var suffix = target.ExactLength is { } length && offset + (long)count <= length - target.KnownSuffix.Length
      ? target.KnownSuffix : "";
    var possible = Math.Min(Math.Min(Math.Max(0, target.Length.Hi - offset), source.Length.Hi), count);
    var guaranteedWrite = Math.Min(Math.Min(Math.Max(0, target.Length.Lo - offset), source.Length.Lo), count);
    var positions = target.Positions().Where(pair => pair.Key < offset || pair.Key - offset >= possible)
      .Concat(source.Positions().Where(pair => pair.Key < guaranteedWrite)
        .Select(pair => new KeyValuePair<long, byte>(offset + pair.Key, pair.Value)));
    return IrStringFacts.WithPositions(target.Length, prefix, suffix, positions);
  }
}
