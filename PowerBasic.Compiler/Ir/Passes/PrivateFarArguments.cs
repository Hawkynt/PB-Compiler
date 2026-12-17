namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Proof that an opaque pointer formal can carry an explicit segment and offset.</summary>
internal static class PrivateFarArguments {

  internal static bool TryAnalyze(IrFunction function, IReadOnlyList<IrCall> sites, out HashSet<int> indices) {
    indices = [];
    for (var index = 0; index < function.Parameters.Count; ++index) {
      var parameter = function.Parameters[index];
      if (!sites.Any(call => call.GetOperand(index + 1) is IrFarPtr))
        continue;

      // The segment is part of an explicit address, not the implicit dynamic-array heap. All
      // callers must supply that same shape; no ordinary near pointer can enter this channel.
      if (function.HasErrorHandler || parameter.Type != IrType.Ptr
          || sites.Any(call => call.GetOperand(index + 1) is not IrFarPtr {
            Segment.Type.IsInteger: true, Segment.Type.Bits: 16,
            Offset.Type.IsInteger: true, Offset.Type.Bits: 16 }))
        return false;
      foreach (var user in parameter.Users)
        if (user is not IrLoad load || !ReferenceEquals(load.Pointer, parameter))
          if (user is not IrStore store || !ReferenceEquals(store.Pointer, parameter)
              || ReferenceEquals(store.Value, parameter))
            return false;
      indices.Add(index);
    }
    return true;
  }
}
