namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>A byte-addressed span of the remaining hot function, including its caller-side overhead.</summary>
public readonly record struct IrCodeSpan(ulong Start, ulong Length) {
  internal bool IsValid => this.Length != 0 && this.Length - 1 <= ulong.MaxValue - this.Start;

  internal bool Fits(ulong boundaryBytes)
    => this.IsValid && this.Length <= boundaryBytes - this.Start % boundaryBytes;
}

/// <summary>Current and predicted placement of the hot function before and after extraction.</summary>
public readonly record struct IrOutlineLayout(IrCodeSpan Before, IrCodeSpan After);

/// <summary>O0402: outlines a safe cold region when it enables a smaller hot span to fit a target boundary.</summary>
public static class LayoutAwareOutlining {

  /// <summary>
  /// Requests current layout facts for each eligible region and extracts only when they establish a fit.
  /// The prediction must include the caller-side replacement, branch, frame and alignment costs and
  /// reflect the current function after any earlier accepted extraction. Null declines the candidate.
  /// </summary>
  public static int Run(IrModule module, int boundaryBytes,
      Func<IrFunction, IReadOnlyList<IrBasicBlock>, IReadOnlyList<IrValue>, IrOutlineLayout?> predictLayout) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(boundaryBytes);
    ArgumentNullException.ThrowIfNull(predictLayout);

    var boundary = (ulong)boundaryBytes;
    return ColdCodeOutlining.Run(module, (function, blocks, liveIns) =>
      predictLayout(function, blocks, liveIns) is { } layout
      && layout.Before.IsValid
      && layout.After.IsValid
      && layout.After.Length < layout.Before.Length
      && !layout.Before.Fits(boundary)
      && layout.After.Fits(boundary));
  }
}
