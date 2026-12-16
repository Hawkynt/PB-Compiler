using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Moves a conditional ordinary load only when its address is safe on both outgoing edges.</summary>
public static class SpeculativeLoadHoisting {
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "spec-load-hoist", Run);
  }

  public static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.HasErrorHandler || fn.HasInlineAsm || fn.AddressTakenBlocks().Count != 0
        || !fn.Blocks.Any(block => block.Terminator is IrCondBr)
        || !fn.AllInstructions.Any(i => i is IrLoad)
        || analyses.Get(IrAnalyses.Dominators) is not { } dom)
      return IrPassResult.Unchanged;

    var ranges = analyses.Get(IrAnalyses.Ranges);
    var identities = analyses.Get(IrAnalyses.PointerIdentity);
    var escape = analyses.Get(IrAnalyses.PointerEscape);
    var count = 0;
    foreach (var block in dom.ReversePostorder) {
      if (block.Terminator is not IrCondBr branch || ReferenceEquals(branch.IfTrue, branch.IfFalse))
        continue;
      if (TryHoist(fn, block, branch.IfTrue, dom, ranges, identities, escape))
        ++count;
      if (TryHoist(fn, block, branch.IfFalse, dom, ranges, identities, escape))
        ++count;
    }
    return count == 0 ? IrPassResult.Unchanged : IrPassResult.ChangedPreservingSets(count, IrAnalysisSets.Cfg);
  }

  private static bool TryHoist(IrFunction fn, IrBasicBlock destination, IrBasicBlock arm,
      IrDominators dom, IrRangeAnalysis? ranges, IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape) {
    if (ReferenceEquals(arm, destination) || ReferenceEquals(arm, fn.Entry)
        || arm.Predecessors.ToList() is not [var predecessor] || !ReferenceEquals(predecessor, destination))
      return false;

    var stores = new List<IrStore>();
    IrGep? gep = null;
    IrBinary? scale = null;
    foreach (var instruction in arm.Instructions) {
      switch (instruction) {
        case IrStore { IsPackedMode13Write: false, IsPackedPrivateWrite: false } store:
          stores.Add(store);
          continue;
        case IrBinary { Op: IrBinaryOp.Mul } mul when scale is null && gep is null:
          scale = mul;
          continue;
        case IrGep address when gep is null:
          gep = address;
          continue;
        case IrLoad { IsDeviceRead: false } load:
          if (gep is not null && !ReferenceEquals(load.Pointer, gep)
              || scale is not null && (gep is null || !ReferenceEquals(gep.ByteOffset, scale)))
            return false;
          if (!TryProveAddress(fn, load.Pointer, load.Type, destination, dom, ranges, gep, scale, out var root))
            return false;
          if (root is IrAlloca slot && (!escape.DoesNotEscape(slot)
              || !HasInitialStore(load, destination)))
            return false;
          foreach (var earlier in stores)
            if (!TryProveAddress(fn, earlier.Pointer, earlier.Value.Type, destination, dom, ranges,
                  null, null, out _)
                || IrAliasAnalysis.MayAlias(load.Pointer, load.Type, earlier.Pointer, earlier.Value.Type, identities))
              return false;
          var anchor = destination.Terminator!;
          if (scale is not null)
            Move(scale, arm, destination, anchor);
          if (gep is not null)
            Move(gep, arm, destination, anchor);
          Move(load, arm, destination, anchor);
          return true;
        default:
          return false; // checks, calls, device observations and all unknown effects are barriers
      }
    }
    return false;
  }

  private static bool TryProveAddress(IrFunction fn, IrValue pointer, IrType type, IrBasicBlock destination,
      IrDominators dom, IrRangeAnalysis? ranges, IrGep? movingGep, IrBinary? movingScale, out IrValue root) {
    root = pointer is IrGep address ? address.BasePtr : pointer;
    if (!type.IsInteger || type.Bits is not (8 or 16 or 32)
        || pointer.Type != IrType.Ptr || !AvailableAt(root, destination, dom)
        || !ReferenceEquals(pointer, movingGep) && !AvailableAt(pointer, destination, dom))
      return false;

    var count = root switch {
      IrGlobalVariable { IsZeroInitialized: true, HasConstantInitializer: false } global
        when global.ValueType == type => global.Count,
      IrAlloca allocation when allocation.Allocated == type && ReferenceEquals(allocation.Parent, fn.Entry)
        => allocation.Count,
      _ => 0,
    };
    var width = type.Bits / 8;
    if (count <= 0 || (long)count * width > short.MaxValue)
      return false;
    if (pointer is not IrGep gep)
      return true;

    var offset = gep.ByteOffset;
    if (gep.ElementType == type)
      return movingScale is null && IsBoundedIndex(offset, count, destination, dom, ranges);
    if (gep.ElementType is not null)
      return false;
    if (offset is IrConstantInt constant)
      return IsCanonicalIndex(constant) && constant.Value >= 0
        && constant.Value % width == 0 && constant.Value / width < count;
    if (width == 1 && movingScale is null)
      return IsBoundedIndex(offset, count, destination, dom, ranges);

    // Numeric BASIC arrays lower to byte offsets. Prove the unscaled index at the destination,
    // not the range of a multiply whose definition may still be on the taken edge.
    if (offset is not IrBinary { Op: IrBinaryOp.Mul, Type.Bits: 32 } mul
        || !ReferenceEquals(mul, movingScale) && !AvailableAt(mul, destination, dom))
      return false;
    var index = mul.Rhs is IrConstantInt rhs && rhs.Value == width ? mul.Lhs
      : mul.Lhs is IrConstantInt lhs && lhs.Value == width ? mul.Rhs : null;
    return index is not null && IsBoundedIndex(index, count, destination, dom, ranges);
  }

  private static bool IsBoundedIndex(IrValue index, int count, IrBasicBlock destination,
      IrDominators dom, IrRangeAnalysis? ranges) {
    if (!index.Type.IsInteger || index.Type.Bits is not (8 or 16 or 32)
        || !AvailableAt(index, destination, dom)
        || index is IrConstantInt constant && !IsCanonicalIndex(constant))
      return false;
    var range = ranges?.RangeAt(index, destination) ?? ValueRange.Top;
    return !range.IsEmpty && range.Lo >= 0 && range.Hi < count;
  }

  private static bool IsCanonicalIndex(IrConstantInt constant)
    => constant.Type.IsInteger && constant.Type.Bits is 8 or 16 or 32
       && ValueRange.OfType(constant.Type).Contains(constant.Value);

  private static bool AvailableAt(IrValue value, IrBasicBlock destination, IrDominators dom)
    => value is not IrInstruction instruction
      || instruction.Parent is { } parent && dom.Dominates(parent, destination);

  private static bool HasInitialStore(IrLoad load, IrBasicBlock destination)
    => destination.Instructions.OfType<IrStore>().Any(store =>
      !store.IsPackedMode13Write && !store.IsPackedPrivateWrite
      && store.Value.Type == load.Type && ReferenceEquals(store.Pointer, load.Pointer));

  private static void Move(IrInstruction instruction, IrBasicBlock from, IrBasicBlock to, IrInstruction anchor) {
    from.Remove(instruction);
    to.InsertBefore(instruction, anchor);
  }
}
