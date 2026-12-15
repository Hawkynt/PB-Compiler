using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Schedules independent integer RAM loads before stores within a short straight-line window.</summary>
public static class LoadStoreMotion {

  private const int _MAX_WINDOW = 8;

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "load-store-motion", Run);
  }

  internal static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm || fn.AddressTakenBlocks().Count != 0
        || analyses.Get(IrAnalyses.Dominators) is not { } dominators)
      return IrPassResult.Unchanged;

    var identities = analyses.Get(IrAnalyses.PointerIdentity);
    var ranges = analyses.Get(IrAnalyses.Ranges);
    var changes = 0;
    foreach (var store in fn.AllInstructions.OfType<IrStore>().ToArray())
      if (store.Parent is { } block && dominators.IsReachable(block)
          && !store.IsPackedMode13Write && !store.IsPackedPrivateWrite
          && IsOrdinaryAccess(store.Pointer, store.Value.Type, block, identities, ranges)
          && TryMove(store, block, dominators, identities, ranges))
        ++changes;

    return changes == 0 ? IrPassResult.Unchanged
      : IrPassResult.ChangedPreservingSets(changes, IrAnalysisSets.Cfg);
  }

  private static bool TryMove(IrStore store, IrBasicBlock block, IrDominators dominators,
      IrPointerIdentityAnalysis identities, IrRangeAnalysis? ranges) {
    var crossed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    var current = block;
    var at = current.Instructions.ToList().IndexOf(store) + 1;
    for (var visited = 0; visited < _MAX_WINDOW && at < current.Instructions.Count; ++visited) {
      var instruction = current.Instructions[at++];
      if (instruction is IrLoad { IsDeviceRead: false } load) {
        if (!IsOrdinaryAccess(load.Pointer, load.Type, current, identities, ranges)
            || IrAliasAnalysis.MayAlias(store.Pointer, store.Value.Type, load.Pointer, load.Type, identities))
          return false;

        // If the load needs an address defined in the window, delay the store instead.
        if (load.Pointer is IrInstruction definition && crossed.Contains(definition)) {
          if (at == current.Instructions.Count)
            return false;
          var anchor = current.Instructions[at];
          block.Remove(store);
          current.InsertBefore(store, anchor);
        } else {
          current.Remove(load);
          block.InsertBefore(load, store);
        }
        return true;
      }

      if (instruction is IrBr branch && ReferenceEquals(current, block)
          && CanCross(block, branch.Target, dominators)) {
        current = branch.Target;
        at = 0;
        continue;
      }

      if (!IsSafeComputation(instruction))
        return false;
      crossed.Add(instruction);
    }
    return false;
  }

  private static bool CanCross(IrBasicBlock from, IrBasicBlock to, IrDominators dominators)
    => !from.IsSourceEmptyLoopHeader && !to.IsSourceEmptyLoopHeader
       && !dominators.Dominates(to, from)
       && to.Predecessors.Count() == 1 && !to.Phis.Any();

  private static bool IsSafeComputation(IrInstruction instruction) => instruction switch {
    IrGep { Type.IsFarPointer: false } => true,
    IrBinary { Type: { IsInteger: true, Bits: <= 32 }, Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
      or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } => true,
    IrCast { Op: IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt, Type.Bits: <= 32,
      Value.Type.Bits: <= 32 } => true,
    _ => false,
  };

  private static bool IsOrdinaryAccess(IrValue pointer, IrType type, IrBasicBlock block,
      IrPointerIdentityAnalysis identities, IrRangeAnalysis? ranges) {
    if (pointer.Type.IsFarPointer || !type.IsInteger || type.Bits is not (8 or 16 or 32)
        || IrAliasAnalysis.StorageBytes(type) is not { } width
        || identities.TryResolve(pointer) is not { IsUniqueObject: true } identity)
      return false;

    var (element, count) = identity.Root switch {
      IrAlloca slot => (slot.Allocated, slot.Count),
      IrGlobalVariable { HasConstantInitializer: false } global => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    if (!element.IsInteger || IrAliasAnalysis.StorageBytes(element) is not { } stride || count <= 0)
      return false;
    var size = (long)stride * count;
    if (size > 65536 || size < width)
      return false;

    var offset = OffsetRange(pointer, identity, block, identities, ranges);
    return !offset.IsEmpty && offset.Lo >= 0 && offset.Hi <= size - width;
  }

  private static ValueRange OffsetRange(IrValue pointer, IrPointerIdentity identity, IrBasicBlock block,
      IrPointerIdentityAnalysis identities, IrRangeAnalysis? ranges) {
    if (identity.ByteOffset is { } offset)
      return ValueRange.Of(offset);
    if (ranges is null || pointer is not IrGep gep
        || identities.TryResolve(gep.BasePtr) is not { ByteOffset: { } baseOffset })
      return ValueRange.Top;

    var stride = gep.ElementType is null ? 1 : IrAliasAnalysis.StorageBytes(gep.ElementType);
    if (stride is not { } bytes)
      return ValueRange.Top;
    return ranges.RangeAt(gep.ByteOffset, block).Multiply(ValueRange.Of(bytes)).Add(ValueRange.Of(baseOffset));
  }
}
