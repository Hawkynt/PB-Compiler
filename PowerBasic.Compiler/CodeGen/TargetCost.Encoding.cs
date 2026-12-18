namespace PowerBasic.Compiler.CodeGen;

/// <summary>Concrete unprefixed 16-bit x86 encoding forms; memory forms use [BX].</summary>
public enum X86Encoding {
  MovRegister,
  MovImmediate,
  AluRegister,
  AluAccumulatorImmediate,
  AluFullImmediate,
  AluShortImmediate,
  IncDecRegister,
  LoadRegister,
  StoreRegister,
  AluMemorySource,
  AluMemoryDestination,
  MultiplyRegister,
  DivideRegister,
  LoopTaken,
  ConditionalBranchTaken,
}

/// <summary>Exact encoded bytes, representative P6 decoded micro-ops (null on earlier tiers),
/// and estimated serial execution cycles under the assumptions in O0174.</summary>
public readonly record struct X86EncodingCost(int Bytes, int? MicroOps, int Cycles);

public sealed partial class TargetCost {
  /// <summary>Maximum instruction decode/issue width; Pentium pairs on its U/V pipes.
  /// Same figure as O0092's <see cref="DecodeWidth"/>, kept as the estimator's name.</summary>
  public int DecoderWidth => this.DecodeWidth;

  /// <summary>Maximum micro-ops for a single-cycle decode in P6 slot zero.</summary>
  public int? ComplexDecoderMicroOps => this.Tier == CpuTier.P6 ? 4 : null;

  /// <summary>Conservative P6 family length limit for parallel decode; simple slots take one micro-op.</summary>
  public int? SimpleDecoderMaxBytes => this.Tier == CpuTier.P6 ? 7 : null;

  /// <summary>Instruction alignment block used for scheduling, not the physical cache-line size.</summary>
  public int? InstructionFetchBlockBytes => this.Tier >= CpuTier.I80486 ? 16 : null;

  /// <summary>Assumed on-chip data cache line in bytes; zero means no assumed cache.</summary>
  public int DataCacheLineBytes => this.Tier switch {
    <= CpuTier.I80386 => 0,
    CpuTier.I80486 => 16,
    _ => 32,
  };

  /// <summary>Whether a P6 instruction fits a simple decode slot. Other tiers have no such slot.</summary>
  public bool CanUseSimpleDecoder(int instructionBytes, int microOps) {
    if (instructionBytes is < 1 or > 15)
      throw new ArgumentOutOfRangeException(nameof(instructionBytes));
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(microOps);
    return this.SimpleDecoderMaxBytes is { } limit && instructionBytes <= limit && microOps == 1;
  }

  /// <summary>Price a legal candidate encoding. Instruction semantics and operand legality remain
  /// the caller's responsibility. The raw costs are independent of the optimization objective.</summary>
  /// <remarks>Intel timing and decoder references, scope and representative estimates are listed in
  /// docs/optimizations/O0174-target-cost-models.md. No execution or throughput simulation is implied.</remarks>
  public X86EncodingCost GetEncodingCost(X86Encoding form) {
    var (bytes, microOps, cycles) = form switch {
      X86Encoding.MovRegister => (2, 1, this._SelectCycles(2, 2, 2, 1, 1, 1)),
      X86Encoding.MovImmediate => (3, 1, this._SelectCycles(4, 2, 2, 1, 1, 1)),
      X86Encoding.AluRegister => (2, 1, this._SelectCycles(3, 2, 2, 1, 1, 1)),
      X86Encoding.AluAccumulatorImmediate or X86Encoding.AluShortImmediate =>
        (3, 1, this._SelectCycles(4, 3, 2, 1, 1, 1)),
      X86Encoding.AluFullImmediate => (4, 1, this._SelectCycles(4, 3, 2, 1, 1, 1)),
      X86Encoding.IncDecRegister => (1, 1, this._SelectCycles(2, 2, 2, 1, 1, 1)),
      X86Encoding.LoadRegister => (2, 1, this._SelectCycles(13, 5, 4, 1, 1, 3)),
      X86Encoding.StoreRegister => (2, 2, this._SelectCycles(14, 3, 2, 1, 1, 1)),
      X86Encoding.AluMemorySource => (2, 2, this._SelectCycles(14, 7, 6, 2, 2, 4)),
      X86Encoding.AluMemoryDestination => (2, 4, this._SelectCycles(21, 7, 7, 3, 3, 4)),
      X86Encoding.MultiplyRegister => (2, 3, this.Mul16Cycles),
      X86Encoding.DivideRegister => (2, 4, this.Div16Cycles),
      X86Encoding.LoopTaken => (2, 4, this._SelectCycles(17, 8, 11, 7, 5, 8)),
      X86Encoding.ConditionalBranchTaken => (2, 1, this._SelectCycles(16, 7, 7, 3, 1, 1)),
      _ => throw new ArgumentOutOfRangeException(nameof(form)),
    };
    return new(bytes, this.Tier == CpuTier.P6 ? microOps : null, cycles);
  }

  /// <summary>Sum serial cycle estimates for a sequence, without modelling dependencies, overlap,
  /// memory penalties or branch paths. An empty sequence costs zero.</summary>
  public long EstimateCycles(ReadOnlySpan<X86Encoding> forms) {
    long cycles = 0;
    foreach (var form in forms)
      cycles += this.GetEncodingCost(form).Cycles;
    return cycles;
  }

  /// <summary>Extra cycles for a known scalar access (one load or store). The split penalty replaces,
  /// rather than adds to, the ordinary alignment penalty. No cache miss or page split is assumed.</summary>
  public int MemoryAccessPenaltyCycles(long address, int widthBytes) {
    ArgumentOutOfRangeException.ThrowIfNegative(address);
    if (widthBytes is not (1 or 2 or 4) || widthBytes > this.MemoryScalarBits / 8)
      throw new ArgumentOutOfRangeException(nameof(widthBytes));

    // Work with offsets rather than address + width, which could overflow.
    if (this.Tier <= CpuTier.I80386) {
      var busBytes = this.MemoryScalarBits / 8;
      return address % busBytes + widthBytes > busBytes
        ? this.Tier == CpuTier.I80386 ? 2 : 4
        : 0;
    }

    var lineBytes = this.DataCacheLineBytes;
    if (address % lineBytes + widthBytes > lineBytes)
      return this.Tier == CpuTier.P6 ? 9 : 6;

    var isMisaligned = this.Tier == CpuTier.P6
      ? address % 4 + widthBytes > 4
      : address % widthBytes != 0;
    return isMisaligned ? 3 : 0;
  }

  private int _SelectCycles(int i86, int i286, int i386, int i486, int p5, int p6) => this.Tier switch {
    CpuTier.I8086 => i86,
    CpuTier.I80286 => i286,
    CpuTier.I80386 => i386,
    CpuTier.I80486 => i486,
    CpuTier.Pentium => p5,
    _ => p6,
  };
}
