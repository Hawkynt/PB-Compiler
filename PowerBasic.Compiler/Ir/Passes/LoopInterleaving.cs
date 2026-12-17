using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0127: issue a second unrolled copy's load before the first copy consumes its load.</summary>
internal static class LoopInterleaving {

  // Bound the extra address preparation kept live alongside the two load results.
  private const int _MAX_MOVED_INSTRUCTIONS = 8;

  internal static bool CanInterleave(IReadOnlyList<IrBasicBlock> blocks) {
    var identities = new IrPointerIdentityAnalysis();
    var loads = 0;
    foreach (var instruction in blocks.SelectMany(b => b.Instructions)) {
      switch (instruction) {
        case IrLoad load when !load.IsDeviceRead && IsScalar(load.Type)
            && IsOrdinary(load.Pointer, identities):
          ++loads;
          break;
        case IrStore store when !store.IsPackedMode13Write && !store.IsPackedPrivateWrite
            && IsScalar(store.Value.Type) && IsOrdinary(store.Pointer, identities):
        case IrBr:
          break;
        default:
          if (!IsPure(instruction))
            return false;
          break;
      }
    }
    return loads == 1;
  }

  /// <summary>
  /// Both copies are straight-line and have already passed CanInterleave before cloning.
  /// Move only the second load and its preparation, including any needed counter advance.
  /// </summary>
  internal static bool TryInterleave(IReadOnlyList<IrBasicBlock> first, IReadOnlyList<IrBasicBlock> second) {
    var earlier = first.SelectMany(b => b.Instructions).Where(i => !i.IsTerminator).ToArray();
    var later = second.SelectMany(b => b.Instructions).Where(i => !i.IsTerminator).ToArray();
    var firstLoad = earlier.OfType<IrLoad>().Single();
    var secondLoad = later.OfType<IrLoad>().Single();
    var tail = earlier.Skip(Array.IndexOf(earlier, firstLoad) + 1).ToArray();
    var prefix = later.Take(Array.IndexOf(later, secondLoad)).ToArray();
    if (prefix.Any(i => !IsPure(i)) || !firstLoad.Users.Any(u => tail.Contains(u)))
      return false;

    // The only memory operation moved is the second read. All writes retain their order.
    var identities = new IrPointerIdentityAnalysis();
    if (tail.OfType<IrStore>().Any(s =>
        IrAliasAnalysis.MayAlias(secondLoad.Pointer, secondLoad.Type, s.Pointer, s.Value.Type, identities)))
      return false;

    var moved = new HashSet<IrInstruction>(prefix, ReferenceEqualityComparer.Instance) { secondLoad };
    var pending = new Stack<IrInstruction>(moved);
    var tailSet = new HashSet<IrInstruction>(tail, ReferenceEqualityComparer.Instance);
    while (pending.TryPop(out var instruction))
      foreach (var operand in instruction.Operands.OfType<IrInstruction>()) {
        if (!tailSet.Contains(operand) || moved.Contains(operand))
          continue;
        if (!IsPure(operand))
          return false;
        moved.Add(operand);
        pending.Push(operand);
      }

    if (moved.Count > _MAX_MOVED_INSTRUCTIONS || firstLoad.Users.Any(moved.Contains))
      return false; // do not extend a dependent chain or consume the first load during preparation

    // Preserve the original topological order of the moved instructions. No CFG or use-list changes:
    // the first copy dominates the second and all other instructions keep their relative order.
    var block = firstLoad.Parent!;
    var anchor = block.Instructions.SkipWhile(i => !ReferenceEquals(i, firstLoad)).Skip(1)
      .First(i => !moved.Contains(i));
    foreach (var instruction in tail.Concat(later).Where(moved.Contains)) {
      instruction.Parent!.Remove(instruction);
      block.InsertBefore(instruction, anchor);
    }
    return true;
  }

  private static bool IsScalar(IrType type) => type.IsInteger && type.Bits is 8 or 16 or 32;

  private static bool IsOrdinary(IrValue pointer, IrPointerIdentityAnalysis identities)
    => pointer.Type.AddressSpace == 0 && identities.TryResolve(pointer) is { IsUniqueObject: true };

  private static bool IsPure(IrInstruction instruction) => instruction switch {
    IrBinary binary => IsScalar(binary.Type) && binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub
      or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor,
    IrCast cast => IsScalar(cast.Type) && cast.Value.Type.IsInteger
      && cast.Op is IrCastOp.Trunc or IrCastOp.ZExt or IrCastOp.SExt,
    IrGep gep => gep.Type.AddressSpace == 0,
    _ => false,
  };
}
