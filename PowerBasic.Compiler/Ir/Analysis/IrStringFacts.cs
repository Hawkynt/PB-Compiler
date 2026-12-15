namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Facts about a PowerBASIC byte string. Prefix and suffix use Latin-1 code units as an immutable
/// byte container; no text decoding or case conversion is implied.
/// </summary>
public readonly record struct IrStringFacts {
  public static readonly IrStringFacts Unknown = new(new(0, long.MaxValue), "", "");
  public static readonly IrStringFacts Empty = new(ValueRange.Of(0), "", "");

  private readonly ValueRange _length;
  private readonly string? _prefix;
  private readonly string? _suffix;

  internal IrStringFacts(ValueRange length, string prefix, string suffix) {
    this._length = length;
    this._prefix = prefix;
    this._suffix = suffix;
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
    if (this.ExactLength is not { } length || index < length - this.KnownSuffix.Length)
      return null;
    return (byte)this.KnownSuffix[(int)(index - (length - this.KnownSuffix.Length))];
  }

  /// <summary>Returns the entire byte vector only when both the length and contents are proven.</summary>
  public string? ExactBytes => this.ExactLength == this.KnownPrefix.Length ? this.KnownPrefix : null;

  internal static IrStringFacts Literal(string bytes) => new(ValueRange.Of(bytes.Length), bytes, bytes);

  internal IrStringFacts Join(IrStringFacts other) => new(this.Length.Join(other.Length),
    Common(this.KnownPrefix, other.KnownPrefix, fromEnd: false),
    Common(this.KnownSuffix, other.KnownSuffix, fromEnd: true));

  private static string Common(string a, string b, bool fromEnd) {
    var count = 0;
    while (count < Math.Min(a.Length, b.Length)
        && (fromEnd ? a[^(count + 1)] == b[^(count + 1)] : a[count] == b[count]))
      ++count;
    return fromEnd ? a[(a.Length - count)..] : a[..count];
  }
}
