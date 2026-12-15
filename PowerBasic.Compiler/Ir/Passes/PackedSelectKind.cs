namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>The word-select kernel's predicate and which inputs are literal zero rather than addresses.</summary>
internal readonly record struct PackedSelectKind(IrCmpPred Predicate, bool ZeroCompare, bool ZeroFalse) {
  internal string Label => $"rt_packed16_select_{this.Predicate.ToString().ToLowerInvariant()}_{(this.ZeroCompare ? 1 : 0)}{(this.ZeroFalse ? 1 : 0)}";

  internal static IEnumerable<PackedSelectKind> All {
    get {
      foreach (var predicate in new[] { IrCmpPred.Eq, IrCmpPred.Ne, IrCmpPred.Sgt, IrCmpPred.Sle,
          IrCmpPred.Slt, IrCmpPred.Sge })
        foreach (var zeroCompare in new[] { false, true })
          foreach (var zeroFalse in new[] { false, true })
            yield return new(predicate, zeroCompare, zeroFalse);
    }
  }

  internal static bool Supports(IrCmpPred predicate) => predicate is
    IrCmpPred.Eq or IrCmpPred.Ne or IrCmpPred.Sgt or IrCmpPred.Sle or IrCmpPred.Slt or IrCmpPred.Sge;

  internal static IrCmpPred Invert(IrCmpPred predicate) => predicate switch {
    IrCmpPred.Eq => IrCmpPred.Ne,
    IrCmpPred.Ne => IrCmpPred.Eq,
    IrCmpPred.Sgt => IrCmpPred.Sle,
    IrCmpPred.Sle => IrCmpPred.Sgt,
    IrCmpPred.Slt => IrCmpPred.Sge,
    IrCmpPred.Sge => IrCmpPred.Slt,
    _ => throw new ArgumentOutOfRangeException(nameof(predicate)),
  };

  internal static IrCmpPred Swap(IrCmpPred predicate) => predicate switch {
    IrCmpPred.Sgt => IrCmpPred.Slt,
    IrCmpPred.Sle => IrCmpPred.Sge,
    IrCmpPred.Slt => IrCmpPred.Sgt,
    IrCmpPred.Sge => IrCmpPred.Sle,
    _ => predicate,
  };
}
