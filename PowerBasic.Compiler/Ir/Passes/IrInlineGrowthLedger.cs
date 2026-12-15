using System.Runtime.CompilerServices;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Accepted code duplication for one middle-end run. Reuse across its sweeps with the same layout
/// geometry; standalone inliner calls get a fresh ledger. Weak keys do not retain discarded callees.
/// </summary>
public sealed class IrInlineGrowthLedger {
  private sealed class Growth {
    public UInt128 Bytes { get; set; }
  }

  private readonly ConditionalWeakTable<IrFunction, Growth> _accepted = new();

  internal UInt128 GetGrowth(IrFunction callee)
    => this._accepted.TryGetValue(callee, out var growth) ? growth.Bytes : 0;

  internal void Record(IrFunction callee, UInt128 bytes) {
    if (bytes != 0)
      this._accepted.GetValue(callee, static _ => new Growth()).Bytes += bytes;
  }
}
