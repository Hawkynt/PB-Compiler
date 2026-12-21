using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Dead-store elimination for memory. O0065 first removes writes to unread byte ranges of
/// compiler-private, non-escaping frame objects across the whole function. O0048 then removes
/// an earlier store when a later store in the same block completely overwrites it before an
/// aliasing load or opaque call can observe it.
/// </summary>
public static class DeadStoreElim {

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "dse", Run);
  }

  /// <summary>
  /// Analysis-aware production entry. Removing stores changes memory/value facts but never CFG
  /// topology, so CFG-derived analyses remain valid while MemorySSA and dependent facts are dropped.
  /// </summary>
  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    var identities = analyses.Get(IrAnalyses.PointerIdentity);
    var escape = analyses.Get(IrAnalyses.PointerEscape);
    var removed = RunCore(fn, identities, escape);
    return removed == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(removed, IrAnalysisSets.Cfg);
  }

  private static int RunCore(
      IrFunction fn,
      IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape) {
    var removed = RemoveUnreadPrivateFrameStores(fn, identities, escape);
    foreach (var block in fn.Blocks) {
      var pending = new List<IrStore>();             // written but not yet observed

      foreach (var inst in block.Instructions.ToList()) {
        switch (inst) {
          case IrStore store:
            foreach (var dead in pending.ToList())
              if (IrAliasAnalysis.CompletelyOverwrites(store, dead, identities)) {
                dead.EraseFromParent();
                pending.Remove(dead);
                ++removed;
              }
            pending.Add(store);
            break;
          case IrLoad load:
            pending.RemoveAll(store =>
              IrAliasAnalysis.MayAlias(
                store.Pointer, store.Value.Type, load.Pointer, load.Type, identities));
            break;
          case IrCall call when IsSegmentTransparent(call):
            // Console output is not pure: it may observe other memory. Only the segment cell
            // has the narrower no-mod/ref contract below.
            pending.RemoveAll(store => !IsSegmentStore(store, identities));
            break;
          case IrCall or IrInlineAsm:
            pending.Clear();                         // opaque code may observe any visible memory
            break;
        }
      }
    }
    return removed;
  }

  private static bool IsSegmentStore(IrStore store, IrPointerIdentityAnalysis identities)
    => store.Value.Type == IrType.I16
      && identities.TryResolve(store.Pointer) is {
        Root: IrGlobalVariable { Name: "rt_defseg", ValueType: var type }, ByteOffset: 0
      } && type == IrType.I16;

  /// <summary>
  /// O0010: these exact runtime ABI entries do not read or write rt_defseg.
  /// DOS Print/Misc and the hosted console runtime use their own output/cursor state.
  /// This is deliberately not a generic purity or memory-effect claim, nor a prefix match.
  /// </summary>
  private static bool IsSegmentTransparent(IrCall call) {
    if (call.Convention != IrCallConvention.Basic || call.Type != IrType.Void
        || call.Callee is not IrFunction { IsDeclaration: true, Convention: IrCallConvention.Basic } callee
        || callee.ReturnType != IrType.Void)
      return false;

    IrType[]? parameters = callee.Name switch {
      "rt_print_nl" or "rt_print_comma" => [],
      "rt_locate" => [IrType.I16, IrType.I16],
      "rt_print_i8" => [IrType.I8],
      "rt_print_i16" => [IrType.I16],
      "rt_print_i32" => [IrType.I32],
      "rt_print_i64" or "rt_print_i64x" => [IrType.I64],
      "rt_print_u8" => [IrType.U8],
      "rt_print_u16" => [IrType.U16],
      "rt_print_u32" => [IrType.U32],
      "rt_print_single" or "rt_print_double" or "rt_print_ext" => [IrType.F80],
      "rt_print_tab" or "rt_print_spc" => [IrType.I32],
      "rt_print_str" => [IrType.Ptr, IrType.I32],
      _ => null,
    };
    if (parameters is null || call.ArgCount != parameters.Length
        || !callee.Parameters.Select(parameter => parameter.Type).SequenceEqual(parameters)
        || !call.Args.Select(argument => argument.Type).SequenceEqual(parameters))
      return false;

    // Literal PRINT reads its buffer. Do not extend the contract to arbitrary pointers
    // (including the segment cell itself) or an out-of-bounds byte count.
    return callee.Name != "rt_print_str"
      || call.GetOperand(1) is IrGlobalVariable { Name: not "rt_defseg", Bytes: { } bytes }
        && call.GetOperand(2) is IrConstantInt { Value: >= 0 } length && length.Value <= bytes.Length;
  }

  /// <summary>
  /// O0065: a compiler-private alloca whose address never escapes can only be observed through
  /// loads derived from that alloca. Therefore a store to a byte range that no such load may
  /// alias is dead on every control-flow path, even when branches, loops or unrelated calls
  /// separate it from function exit.
  /// </summary>
  private static int RemoveUnreadPrivateFrameStores(
      IrFunction fn,
      IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape) {
    var privateFrames = fn.AllInstructions
      .OfType<IrAlloca>()
      .Where(alloca => !alloca.IsSourceVariable && escape.DoesNotEscape(alloca))
      .ToHashSet(ReferenceEqualityComparer.Instance);
    if (privateFrames.Count == 0)
      return 0;

    var loadsByFrame = new Dictionary<IrAlloca, List<IrLoad>>(ReferenceEqualityComparer.Instance);
    foreach (var load in fn.AllInstructions.OfType<IrLoad>()) {
      var root = identities.TryResolve(load.Pointer)?.Root as IrAlloca;
      if (root is null || !privateFrames.Contains(root))
        continue;
      if (!loadsByFrame.TryGetValue(root, out var loads))
        loadsByFrame[root] = loads = [];
      loads.Add(load);
    }

    var removed = 0;
    foreach (var store in fn.AllInstructions.OfType<IrStore>().ToList()) {
      var root = identities.TryResolve(store.Pointer)?.Root as IrAlloca;
      if (root is null || !privateFrames.Contains(root))
        continue;
      if (loadsByFrame.TryGetValue(root, out var loads)
          && loads.Any(load =>
            IrAliasAnalysis.MayAlias(
              store.Pointer, store.Value.Type, load.Pointer, load.Type, identities)))
        continue;
      store.EraseFromParent();
      ++removed;
    }
    return removed;
  }


}
