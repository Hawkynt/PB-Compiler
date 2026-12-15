namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0401 pre-selection code-footprint estimate. Geometry is explicit so callers can supply target
/// information; the default is a target-neutral proxy, not a measured native layout.
/// </summary>
public sealed class IrInlineLayout {
  public static IrInlineLayout Default { get; } = new(4, 64, 4096);

  public int InstructionBytes { get; }
  public int CacheLineBytes { get; }
  public int PageBytes { get; }

  public IrInlineLayout(int instructionBytes, int cacheLineBytes, int pageBytes) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(instructionBytes);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cacheLineBytes);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageBytes);
    this.InstructionBytes = instructionBytes;
    this.CacheLineBytes = cacheLineBytes;
    this.PageBytes = pageBytes;
  }

  internal UInt128 GrowthBytes(int calleeInstructions, int argumentCount)
    => (UInt128)Math.Max(0L, (long)calleeInstructions - 2 - argumentCount) * (uint)this.InstructionBytes;

  internal bool Fits(IrFunction caller, int calleeInstructions, int budget, UInt128 growth, UInt128 priorGrowth) {
    if (calleeInstructions > budget)
      return false;
    if (growth == 0)
      return true;

    var before = (UInt128)(uint)caller.AllInstructions.Count() * (uint)this.InstructionBytes;
    var after = before + growth;
    var duplicated = priorGrowth + growth;
    var line = (uint)this.CacheLineBytes;
    var page = (uint)this.PageBytes;

    // Price both the caller's newly occupied units and copies of this body elsewhere in the module.
    // The greater charge avoids counting the same growth twice; an incomplete duplicate page is
    // charged only when the caller's footprint actually crosses a page boundary.
    var lines = UInt128.Max(RoundUp(after, line) - RoundUp(before, line), RoundUp(duplicated, line));
    var pages = UInt128.Max(RoundUp(after, page) - RoundUp(before, page), duplicated / page);
    return (UInt128)(uint)calleeInstructions + lines + 8 * pages <= (uint)budget;
  }

  private static UInt128 RoundUp(UInt128 bytes, uint unit)
    => bytes / unit + (bytes % unit == 0 ? 0u : 1u);
}
