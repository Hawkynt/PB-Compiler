using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Intra-block load/store forwarding — the memory analogue of what mem2reg does for
/// promotable scalars, for the addresses that stay in memory (array elements, BYREF
/// targets). Within a block it forwards a load from the value most recently stored to
/// the same address, and reuses an earlier load of an unchanged address. Run after GVN
/// so congruent address computations are already one SSA value; intervening writes are
/// disambiguated by the shared width-aware <see cref="IrAliasAnalysis"/>. Any may-aliasing
/// store or an unproven call conservatively invalidates the affected cache entries.
/// </summary>
public static class RedundantMemory {

  public static int Run(IrFunction fn) => Run(fn, linearPointerAddresses: false);

  /// <summary>Enables dominating byte-address guard facts only on a compatible target.</summary>
  public static int Run(IrFunction fn, bool linearPointerAddresses) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "memopt",
      (function, analyses) => Run(function, analyses, linearPointerAddresses));
  }

  /// <summary>
  /// Analysis-aware production entry. Forwarding/removing loads changes value and memory facts but
  /// not CFG topology, so only CFG-derived analyses survive a successful rewrite.
  /// </summary>
  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses)
    => Run(fn, analyses, linearPointerAddresses: false);

  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses, bool linearPointerAddresses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    var dominators = linearPointerAddresses && !fn.HasErrorHandler && !fn.HasInlineAsm
      && fn.AddressTakenBlocks().Count == 0 ? analyses.Get(IrAnalyses.Dominators) : null;
    var removed = RunCore(fn, analyses.Get(IrAnalyses.PointerIdentity), analyses.ModuleAnalyses, dominators);
    return removed == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(removed, IrAnalysisSets.Cfg);
  }

  private static int RunCore(IrFunction fn, IrPointerIdentityAnalysis identities,
      IrModuleAnalysisManager? moduleAnalyses, IrDominators? dominators) {
    var removed = 0;
    foreach (var block in fn.Blocks) {
      var stored = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);   // *ptr currently holds
      var loaded = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);   // a value already read from *ptr

      foreach (var inst in block.Instructions.ToList()) {
        switch (inst) {
          case IrLoad { IsDeviceRead: true }:
          case IrStore { IsPackedMode13Write: true }:
            stored.Clear();
            loaded.Clear();
            break;
          case IrLoad load: {
            // MBF is a storage encoding, not a register value. Forwarding an FPToMbf store into an
            // MbfToFP load erases the cell address the target conversion routine requires, and the
            // two casts cannot cancel because their composition performs the format's quantization.
            if (load.Type.IsMbf)
              break;
            var p = load.Pointer;
            if (stored.TryGetValue(p, out var sv) && sv.Type.Equals(load.Type)) {
              load.ReplaceAllUsesWith(sv);
              load.EraseFromParent();
              ++removed;
            } else if (loaded.TryGetValue(p, out var lv) && lv.Type.Equals(load.Type)) {
              load.ReplaceAllUsesWith(lv);
              load.EraseFromParent();
              ++removed;
            } else {
              loaded[p] = load;
            }
            break;
          }
          case IrStore store: {
            var p = store.Pointer;
            Invalidate(stored, p, store.Value.Type, identities, block, dominators);
            Invalidate(loaded, p, store.Value.Type, identities, block, dominators);
            if (!store.Value.Type.IsMbf)
              stored[p] = store.Value;
            break;
          }
          case IrCall { Callee: IrFunction callee } when !callee.IsDeclaration && !callee.NoInline
              && (stored.Count != 0 || loaded.Count != 0) && moduleAnalyses is not null
              && moduleAnalyses.Get(IrModuleAnalyses.FunctionSummaries).For(callee)
                is { WritesMemory: false, CanDiscard: true }:
            break;
          case IrCall:
            stored.Clear();
            loaded.Clear();
            break;
        }
      }
    }
    return removed;
  }

  private static void Invalidate(
      Dictionary<IrValue, IrValue> cache,
      IrValue writtenPointer,
      IrType writtenType,
      IrPointerIdentityAnalysis identities,
      IrBasicBlock block,
      IrDominators? dominators) {
    foreach (var key in cache.Keys.ToList()) {
      var alias = dominators is null
        ? IrAliasAnalysis.Alias(key, cache[key].Type, writtenPointer, writtenType, identities)
        : IrAliasAnalysis.AliasAt(key, cache[key].Type, writtenPointer, writtenType, block, dominators, identities);
      if (alias != IrAliasResult.NoAlias)
        cache.Remove(key);
    }
  }
}
