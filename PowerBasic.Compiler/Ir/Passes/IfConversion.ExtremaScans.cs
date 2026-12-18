namespace PowerBasic.Compiler.Ir.Passes;

public static partial class IfConversion {

  /// <summary>
  /// O0073: turn a loop-carried integer minimum/maximum's empty update triangle into a
  /// flag-select. Both values are already available at the comparison; no loads are moved.
  /// </summary>
  public static int RunExtremaScans(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm || IrDominators.Build(fn) is not { } dominators)
      return 0;
    var converted = 0;
    foreach (var block in fn.Blocks.ToList())
      if (block.Parent is not null && block.Terminator is IrCondBr branch
          && TryConvertExtremaTriangle(fn, block, branch, dominators))
        ++converted;
    return converted;
  }

  private static bool TryConvertExtremaTriangle(
      IrFunction fn, IrBasicBlock block, IrCondBr branch, IrDominators dominators) {
    if (branch.Condition is not IrCmp { Pred: IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge
          or IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge } compare
        || !ReferenceEquals(compare.Parent, block)
        || compare.Lhs.Type is not { IsInteger: true, Bits: 16 }
        || !Equals(compare.Lhs.Type, compare.Rhs.Type))
      return false;

    var (arm, merge) = (branch.IfTrue, branch.IfFalse);
    var armOnTrue = true;
    if (!IsEmptyForward(arm, out var target) || !ReferenceEquals(target, merge)) {
      (arm, merge) = (merge, arm);
      armOnTrue = false;
      if (!IsEmptyForward(arm, out target) || !ReferenceEquals(target, merge))
        return false;
    }
    if (ReferenceEquals(block, merge) || ReferenceEquals(block, arm)
        || arm.IsSourceEmptyLoopHeader || fn.AddressTakenBlocks().Contains(arm) || !SinglePred(arm, block)
        || merge.Predecessors.Count() != 2 || !merge.Predecessors.Contains(block)
        || !merge.Predecessors.Contains(arm)
        || merge.Phis.ToList() is not [var phi]
        || phi.IncomingFrom(arm) is not { } viaArm || phi.IncomingFrom(block) is not { } direct
        || !((ReferenceEquals(viaArm, compare.Lhs) && ReferenceEquals(direct, compare.Rhs))
          || (ReferenceEquals(viaArm, compare.Rhs) && ReferenceEquals(direct, compare.Lhs))))
      return false;

    // It must be a reduction, not merely a scalar conditional assignment. The old accumulator
    // is a header phi, and the merged value flows back into it on an edge dominated by this merge.
    var accumulator = viaArm as IrPhi ?? direct as IrPhi;
    if (accumulator?.Parent is not { } header || !dominators.Dominates(header, block)
        || !accumulator.IncomingBlocks.Any(from => dominators.Dominates(merge, from)
          && ReferenceEquals(accumulator.IncomingFrom(from), phi)))
      return false;

    var select = block.InsertBefore(
      new IrSelect(compare, armOnTrue ? viaArm : direct, armOnTrue ? direct : viaArm), branch);
    phi.ReplaceAllUsesWith(select);
    phi.EraseFromParent();
    branch.EraseFromParent();
    block.Append(new IrBr(merge));
    fn.RemoveBlock(arm);
    return true;
  }
}
