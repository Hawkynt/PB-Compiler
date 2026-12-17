using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// A symbol with a fixed address: a global variable or a function. Its IR value is
/// always a pointer (<see cref="IrType.Ptr"/>) — the address of the symbol — while
/// the type stored at that address travels separately.
/// </summary>
public abstract class IrGlobalValue : IrValue {
  protected IrGlobalValue(string name) : base(IrType.Ptr) => this.Name = name;

  /// <summary>The symbol name (never null for a global value).</summary>
  public new string Name {
    get => base.Name!;
    set => base.Name = value;
  }
}

/// <summary>A module-level variable. <see cref="ValueType"/> is the type stored at its address.</summary>
public sealed class IrGlobalVariable(string name, IrType valueType) : IrGlobalValue(name) {
  /// <summary>The type of the value held in this global's storage (the element type for an array/blob).</summary>
  public IrType ValueType { get; } = valueType;

  /// <summary>True when the global has no initializer and may live in BSS.</summary>
  public bool IsZeroInitialized { get; set; } = true;

  /// <summary>Constant initializer bytes (a string literal / DATA blob), or null for typed storage.</summary>
  public byte[]? Bytes { get; init; }

  /// <summary>
  /// Target-independent floating initializer values. These are kept typed rather than serialized into
  /// <see cref="Bytes"/> so LLVM/C emission does not accidentally inherit the compiler host's byte
  /// order. The x86-16 backend serializes them only at its target-specific data boundary.
  /// </summary>
  public double[]? FloatingValues { get; init; }

  /// <summary>Exact architectural binary80 initializer values, one per element.</summary>
  public IrFloat80[]? ExtendedValues { get; init; }

  /// <summary>Whether the extended initializer has a valid, exclusive storage shape.</summary>
  public bool HasValidExtendedInitializer => this.ExtendedValues is not { } values
    || this.ValueType.Equals(IrType.F80) && this.Count > 0 && values.Length == this.Count
       && this.Bytes is null && this.FloatingValues is null && this.IntegerValues is null
       && !this.IsZeroInitialized && values.All(value => value.IsCanonical);

  /// <summary>Target-independent integer initializer bit patterns, one per element.</summary>
  public long[]? IntegerValues { get; init; }

  /// <summary>Whether the integer initializer agrees with the global's storage shape.</summary>
  public bool HasValidIntegerInitializer => this.IntegerValues is not { } values
    || this.ValueType.IsInteger && this.ValueType.Bits is 8 or 16 or 32 or 64
       && this.Count > 0 && values.Length == this.Count && this.Bytes is null && this.FloatingValues is null && this.ExtendedValues is null
       && !this.IsZeroInitialized;

  /// <summary>Serializes typed integer data for a little-endian machine backend, not for hosted IR.</summary>
  public byte[] GetIntegerInitializerLittleEndian() {
    if (this.IntegerValues is not { } values || !this.HasValidIntegerInitializer)
      throw new InvalidOperationException($"global '{this.Name}' has no valid integer initializer");
    var width = this.ValueType.Bits / 8;
    var bytes = new byte[checked(values.Length * width)];
    for (var i = 0; i < values.Length; ++i)
      for (var j = 0; j < width; ++j)
        bytes[i * width + j] = unchecked((byte)((ulong)values[i] >> (j * 8)));
    return bytes;
  }

  /// <summary>Whether this compiler-owned lookup object has an addressable typed initializer.</summary>
  public bool HasLookupTableInitializer => this.Name.StartsWith(".lut.", StringComparison.Ordinal)
    && !this.IsZeroInitialized && this.Count > 0
    && (this.ValueType.IsInteger && this.HasValidIntegerInitializer
      && this.FloatingValues is null && this.ExtendedValues is null
      && (this.IntegerValues is not null || this.ValueType.Bits == 8 && this.Bytes?.Length == this.Count)
      || this.ValueType.IsIeeeFloat && this.Bytes is null && this.IntegerValues is null
      && (this.ExtendedValues is not null && this.HasValidExtendedInitializer
        || this.ExtendedValues is null && this.ValueType.Bits is 32 or 64 && this.FloatingValues?.Length == this.Count));

  /// <summary>Materializes a typed lookup table at a little-endian machine storage boundary.</summary>
  public byte[] GetLookupTableInitializerLittleEndian() {
    if (!this.HasLookupTableInitializer)
      throw new InvalidOperationException($"global '{this.Name}' has no valid lookup initializer");
    if (this.IntegerValues is not null)
      return this.GetIntegerInitializerLittleEndian();
    if (this.Bytes is not null)
      return this.Bytes;
    var width = this.ValueType.Bits / 8;
    var bytes = new byte[checked(this.Count * width)];
    for (var i = 0; i < this.Count; ++i) {
      var element = bytes.AsSpan(i * width, width);
      if (this.ExtendedValues is { } extended) {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(element, extended[i].Significand);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(element[8..], extended[i].SignExponent);
      } else if (width == 4)
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(element, BitConverter.SingleToInt32Bits((float)this.FloatingValues![i]));
      else
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(element, BitConverter.DoubleToInt64Bits(this.FloatingValues![i]));
    }
    return bytes;
  }

  /// <summary>Element count: greater than one for an array global (a module-level <c>DIM</c>).</summary>
  public int Count { get; init; } = 1;

  /// <summary>Final-layout ownership of a proven read-only literal; null keeps it in the tail pool.</summary>
  internal LiteralPoolRegion? HotLiteralRegion { get; set; }

  /// <summary>Whether this global carries an explicit constant initializer rather than BSS storage.</summary>
  public bool HasConstantInitializer => this.Bytes is not null || this.FloatingValues is not null || this.IntegerValues is not null || this.ExtendedValues is not null;
}
