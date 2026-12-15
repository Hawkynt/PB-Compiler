namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Facts about a PowerBASIC byte string. Prefix and suffix use Latin-1 code units as an immutable
/// byte container; no text decoding or case conversion is implied.
/// </summary>
public readonly record struct IrStringFacts {
  public static readonly IrStringFacts Unknown = new(new(0, long.MaxValue), "", "");
  public static readonly IrStringFacts Empty = new(ValueRange.Of(0), "", "");

  private const int _MAX_SPARSE_BYTES = 64;
  private readonly ValueRange _length;
  private readonly string? _prefix;
  private readonly string? _suffix;
  private readonly IReadOnlyDictionary<long, byte>? _positions;

  internal IrStringFacts(ValueRange length, string prefix, string suffix, IReadOnlyDictionary<long, byte>? positions = null) {
    this._length = length;
    this._prefix = prefix;
    this._suffix = suffix;
    this._positions = positions;
  }

  public ValueRange Length => this._prefix is null ? new(0, long.MaxValue) : this._length;
  public string KnownPrefix => this._prefix ?? "";
  public string KnownSuffix => this._suffix ?? "";
  public bool IsEmpty => this.Length.Hi == 0;
  public bool IsNonEmpty => this.Length.Lo > 0;
  public long? ExactLength => this.Length.Lo == this.Length.Hi ? this.Length.Lo : null;

  /// <summary>A byte at a zero-based position, or null when it is not guaranteed.</summary>
  public byte? KnownByteAt(long index) {
    if (index < 0 || index >= this.Length.Lo)
      return null;
    if (index < this.KnownPrefix.Length)
      return (byte)this.KnownPrefix[(int)index];
    if (this.ExactLength is { } length && index >= length - this.KnownSuffix.Length)
      return (byte)this.KnownSuffix[(int)(index - (length - this.KnownSuffix.Length))];
    return this._positions is not null && this._positions.TryGetValue(index, out var value) ? value : null;
  }

  /// <summary>Returns the entire byte vector only when both the length and contents are proven.</summary>
  public string? ExactBytes => this.ExactLength == this.KnownPrefix.Length ? this.KnownPrefix : null;

  internal static IrStringFacts Literal(string bytes) => new(ValueRange.Of(bytes.Length), bytes, bytes);

  internal IrStringFacts Join(IrStringFacts other) {
    var length = this.Length.Join(other.Length);
    var prefix = Common(this.KnownPrefix, other.KnownPrefix, fromEnd: false);
    var suffix = Common(this.KnownSuffix, other.KnownSuffix, fromEnd: true);
    return WithPositions(length, prefix, suffix,
      this.Positions().Where(pair => other.KnownByteAt(pair.Key) == pair.Value));
  }

  /// <summary>Absolute known positions, including ends whose absolute position is established.</summary>
  internal IEnumerable<KeyValuePair<long, byte>> Positions() {
    for (var i = 0; i < this.KnownPrefix.Length; ++i)
      yield return new(i, (byte)this.KnownPrefix[i]);
    if (this.ExactLength is { } length)
      for (var i = 0; i < this.KnownSuffix.Length; ++i)
        yield return new(length - this.KnownSuffix.Length + i, (byte)this.KnownSuffix[i]);
    if (this._positions is not null)
      foreach (var pair in this._positions)
        yield return pair;
  }

  internal IrStringFacts RefineLength(ValueRange length) =>
    new(length, this.KnownPrefix, this.KnownSuffix, this._positions);

  /// <summary>Keep a bounded set of additional interior bytes, dropping redundant end facts.</summary>
  internal static IrStringFacts WithPositions(ValueRange length, string prefix, string suffix,
      IEnumerable<KeyValuePair<long, byte>> positions) {
    Dictionary<long, byte>? sparse = null;
    foreach (var (index, value) in positions) {
      if (index < prefix.Length || index >= length.Lo
          || length.Lo == length.Hi && index >= length.Hi - suffix.Length)
        continue;
      sparse ??= [];
      sparse.TryAdd(index, value);
      if (sparse.Count >= _MAX_SPARSE_BYTES)
        break;
    }
    return new(length, prefix, suffix, sparse);
  }

  private static string Common(string a, string b, bool fromEnd) {
    var count = 0;
    while (count < Math.Min(a.Length, b.Length)
        && (fromEnd ? a[^(count + 1)] == b[^(count + 1)] : a[count] == b[count]))
      ++count;
    return fromEnd ? a[(a.Length - count)..] : a[..count];
  }
}
