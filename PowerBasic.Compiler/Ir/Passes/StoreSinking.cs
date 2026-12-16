using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0253: defer ordinary stores without changing their observable memory effects.</summary>
public static class StoreSinking {

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "store-sink", Run);
  }

  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm || analyses.Get(IrAnalyses.Dominators) is not { } dom)
      return IrPassResult.Unchanged;

    var identities = analyses.Get(IrAnalyses.PointerIdentity);
    var escape = analyses.Get(IrAnalyses.PointerEscape);
    var changes = 0;
    foreach (var block in dom.ReversePostorder)
      changes += SinkWithinBlock(block, identities);
    foreach (var block in dom.ReversePostorder)
      changes += MergeIncomingStores(block, dom, identities);
    foreach (var loop in analyses.Get(IrAnalyses.Loops).Loops.OrderBy(loop => loop.Blocks.Count))
      changes += SinkLoopStore(loop, dom, identities, escape);

    return changes == 0
      ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(changes, IrAnalysisSets.Cfg);
  }

  private static int SinkWithinBlock(IrBasicBlock block, IrPointerIdentityAnalysis identities) {
    if (block.IsSourceEmptyLoopHeader || block.Terminator is null)
      return 0;
    var changes = 0;
    // Moving an instruction later leaves all earlier indices unchanged.
    for (var index = block.Instructions.Count - 2; index >= 0; --index) {
      if (block.Instructions[index] is not IrStore store || !IsOrdinaryStore(store, identities))
        continue;
      var next = index + 1;
      while (CanCross(store, block.Instructions[next], identities))
        ++next;
      if (next == index + 1)
        continue;
      var barrier = block.Instructions[next];
      block.Remove(store);
      block.InsertBefore(store, barrier);
      ++changes;
    }
    return changes;
  }

  private static int MergeIncomingStores(
      IrBasicBlock join, IrDominators dom, IrPointerIdentityAnalysis identities) {
    if (join.IsSourceEmptyLoopHeader || join.Terminator is null)
      return 0;
    var predecessors = join.Predecessors.ToArray();
    if (predecessors.Length < 2)
      return 0;

    var stores = new List<IrStore>();
    foreach (var pred in predecessors) {
      if (ReferenceEquals(pred, join) || !dom.IsReachable(pred) || pred.IsSourceEmptyLoopHeader
          || pred.Terminator is not IrBr || pred.Instructions.Count < 2
          || pred.Instructions[^2] is not IrStore store || !IsOrdinaryStore(store, identities))
        return 0;
      stores.Add(store);
    }

    var first = stores[0];
    var location = identities.TryResolve(first.Pointer)!.Value;
    if (stores.Any(store => store.Value.Type != first.Value.Type
        || identities.TryResolve(store.Pointer) != location))
      return 0;

    // Prefer the existing dominating address. If arms computed their own equivalent addresses,
    // reconstruct the known byte displacement from the common object, not an arbitrary arm's SSA value.
    var reuseAddress = IsAvailableAtEntry(first.Pointer, join, dom);
    if (!reuseAddress && (!IsAvailableAtEntry(location.Root, join, dom)
        || location.ByteOffset is not (>= 0 and <= int.MaxValue)))
      return 0;

    IrValue value = first.Value;
    if (stores.Any(store => !ReferenceEquals(store.Value, value))) {
      var phi = join.AppendPhi(new IrPhi(value.Type));
      foreach (var store in stores)
        phi.AddIncoming(store.Value, store.Parent!);
      value = phi;
    }
    var index = join.Phis.Count();
    var pointer = reuseAddress ? first.Pointer : location.Root;
    if (!reuseAddress && location.ByteOffset is > 0)
      pointer = join.InsertAt(index++, new IrGep(pointer, IrBuilder.ConstI32((int)location.ByteOffset.Value)));
    join.InsertAt(index, new IrStore(value, pointer));
    foreach (var store in stores)
      store.EraseFromParent();
    return 1;
  }

  private static bool IsAvailableAtEntry(IrValue value, IrBasicBlock block, IrDominators dom)
    => value is not IrInstruction def
       || def.Parent is { } parent && !ReferenceEquals(parent, block) && dom.Dominates(parent, block);

  private static int SinkLoopStore(IrLoopAnalysis.Loop loop, IrDominators dom,
      IrPointerIdentityAnalysis identities, IrPointerEscapeAnalysis escape) {
    if (loop.ExitBlocks.Count == 0 || loop.Blocks.Any(block => block.IsSourceEmptyLoopHeader
        || block.Terminator is not (IrBr or IrCondBr)))
      return 0;
    var stores = loop.Blocks.SelectMany(block => block.Instructions).OfType<IrStore>().ToArray();
    if (stores.Length != 1)
      return 0;
    var store = stores[0];
    if (!IsOrdinaryStore(store, identities)
        || identities.TryResolve(store.Pointer)?.Root is not IrAlloca slot
        || slot.Parent is null || loop.Contains(slot.Parent) || !escape.DoesNotEscape(slot)
        || store.Pointer is IrInstruction address && (address.Parent is null || loop.Contains(address.Parent)))
      return 0;

    // Dedicated, dominated exits guarantee that the stored SSA value exists on every incoming edge.
    // In particular a zero-trip bypass or early EXIT FOR cannot manufacture a write.
    var source = store.Parent!;
    if (loop.ExitBlocks.Any(exit => exit.Terminator is null || !dom.Dominates(source, exit)
        || exit.Predecessors.Any(pred => !loop.Contains(pred) || !dom.IsReachable(pred))))
      return 0;
    if (loop.Blocks.SelectMany(block => block.Instructions).Any(inst => !ReferenceEquals(inst, store)
        && inst is not (IrPhi or IrBr or IrCondBr) && !CanCross(store, inst, identities)))
      return 0;

    var value = store.Value;
    var pointer = store.Pointer;
    source.Remove(store);
    for (var i = 0; i < loop.ExitBlocks.Count; ++i) {
      var exit = loop.ExitBlocks[i];
      exit.InsertAt(exit.Phis.Count(), i == 0 ? store : new IrStore(value, pointer));
    }
    return 1;
  }

  private static bool CanCross(IrStore store, IrInstruction inst, IrPointerIdentityAnalysis identities) {
    // Calls, stores, terminators, lifetime changes and unknown memory accesses are barriers.
    if (inst is IrLoad load)
      return !load.IsDeviceRead && IsOrdinaryLocation(load.Pointer, load.Type, identities)
        && !IrAliasAnalysis.MayAlias(store.Pointer, store.Value.Type, load.Pointer, load.Type, identities);
    return inst switch {
      IrBinary or IrCmp or IrCast => inst.Type.IsInteger && inst.Operands.All(op => op.Type.IsInteger)
        && IrEffects.ForInstruction(inst).CanSpeculate,
      IrGep => true,
      _ => false,
    };
  }

  private static bool IsOrdinaryStore(IrStore store, IrPointerIdentityAnalysis identities)
    => !store.IsPackedMode13Write && !store.IsPackedPrivateWrite
       && IsOrdinaryLocation(store.Pointer, store.Value.Type, identities);

  private static bool IsOrdinaryLocation(IrValue pointer, IrType type, IrPointerIdentityAnalysis identities) {
    if (pointer.Type != IrType.Ptr || !type.IsInteger || type.Bits is not (8 or 16 or 32 or 64)
        || identities.TryResolve(pointer) is not { ByteOffset: { } offset, IsUniqueObject: true } identity
        || offset < 0 || IrAliasAnalysis.StorageBytes(type) is not { } width)
      return false;
    var (element, count) = identity.Root switch {
      IrAlloca { EnvRole: ClosureEnvRole.None } slot => (slot.Allocated, slot.Count),
      IrGlobalVariable { HasConstantInitializer: false } global => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    return count > 0 && IrAliasAnalysis.StorageBytes(element) is { } size
      && offset <= (long)size * count - width;
  }
}
