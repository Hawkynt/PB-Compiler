namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0169 — proof for a private comparison result carried in the native CPU flags.</summary>
internal static class ReturnedConditionConvention {

  internal static IrCmpPred? Analyze(IrFunction function, IReadOnlyList<IrCall> sites) {
    if (function.ReturnType is not { IsInteger: true, Bits: 1 or 16 } || function.ReturnsClosure)
      return null;

    IrCmpPred? predicate = null;
    foreach (var ret in function.AllInstructions.OfType<IrRet>()) {
      if (ComparisonOf(ret) is not { } comparison || predicate is { } prior && prior != comparison.Pred)
        return null;
      predicate = comparison.Pred;
    }
    if (predicate is null)
      return null;

    foreach (var call in sites) {
      if (call.Parent is not { Parent: { HasErrorHandler: false }, Terminator: IrCondBr branch }
          || BranchCall(branch) is not { } use || !ReferenceEquals(use.Call, call))
        return null;
    }
    return predicate;
  }

  // The return comparison must be adjacent and single-use; an extension only changes its
  // numeric spelling (0/1 or 0/-1), not the truth tested by the caller.
  internal static IrCmp? ComparisonOf(IrRet ret) {
    if (ret.Parent is not { } block)
      return null;
    var instructions = block.Instructions;
    IrCmp? comparison = null;
    if (instructions is [.., IrCmp cmp, IrRet last] && ReferenceEquals(last, ret)
        && ReferenceEquals(ret.Value, cmp) && cmp.Users.Count == 1)
      comparison = cmp;
    else if (instructions is [.., IrCmp widened, IrCast extension, IrRet tail]
        && ReferenceEquals(tail, ret) && ReferenceEquals(ret.Value, extension)
        && ReferenceEquals(extension.Value, widened) && extension.Users.Count == 1
        && widened.Users.Count == 1 && extension.Op is IrCastOp.SExt or IrCastOp.ZExt)
      comparison = widened;

    return comparison is { Lhs.Type.IsInteger: true, Lhs.Type.Bits: 16,
        Rhs.Type.IsInteger: true, Rhs.Type.Bits: 16,
        Pred: IrCmpPred.Eq or IrCmpPred.Ne or IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt
          or IrCmpPred.Sge or IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge }
      ? comparison : null;
  }

  // The call is the final non-terminator operation, apart from an optional zero test. A later
  // calculation could overwrite the returned flags; any additional use needs the numeric value.
  internal static (IrCall Call, bool Invert)? BranchCall(IrCondBr branch) {
    if (branch.Parent is not { } block)
      return null;
    if (block.Instructions is [.., IrCall direct, IrCondBr last]
        && ReferenceEquals(last, branch) && ReferenceEquals(branch.Condition, direct)
        && direct.Users.Count == 1 && direct.Type.IsBool)
      return (direct, false);

    if (block.Instructions is not [.., IrCall call, IrCmp test, IrCondBr tail]
        || !ReferenceEquals(tail, branch) || !ReferenceEquals(branch.Condition, test)
        || test.Users.Count != 1 || call.Users.Count != 1 || test.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne))
      return null;
    if (ReferenceEquals(test.Lhs, call) && test.Rhs is IrConstantInt { Value: 0 }
        || ReferenceEquals(test.Rhs, call) && test.Lhs is IrConstantInt { Value: 0 })
      return (call, test.Pred == IrCmpPred.Eq);
    return null;
  }
}
