namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0391: folds exactly congruent, structurally cold blocks without a SIZE-only gate.</summary>
public static class ColdCodeDeduplication {

  /// <summary>Redirects explicit incoming edges to the first congruent cold block.</summary>
  public static int Run(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    if (function.Entry is null || function.HasErrorHandler || function.HasInlineAsm)
      return 0;

    var addressed = function.AddressTakenBlocks();
    var survivors = new List<IrBasicBlock>();
    var changes = 0;
    foreach (var block in function.Blocks.ToArray()) {
      if (!IsCandidate(function, block, addressed))
        continue;

      var survivor = survivors.FirstOrDefault(candidate => Congruent(candidate, block));
      if (survivor is null) {
        survivors.Add(block);
        continue;
      }

      foreach (var predecessor in block.Predecessors.ToArray())
        Retarget(predecessor.Terminator!, block, survivor);
      function.RemoveBlock(block);
      ++changes;
    }
    return changes;
  }

  private static bool IsCandidate(IrFunction function, IrBasicBlock block, HashSet<IrBasicBlock> addressed) {
    if (ReferenceEquals(block, function.Entry) || addressed.Contains(block) || block.IsSourceEmptyLoopHeader
        || block.Instructions.Count < 2 || block.Terminator is not (IrRet or IrUnreachable or IrBr))
      return false;
    if (block.Terminator is IrBr branch && (ReferenceEquals(branch.Target, block) || branch.Target.Phis.Any()))
      return false;

    // No implicit, switch or indirect entries, and no phi edge values to reconcile.
    var predecessors = block.Predecessors.ToArray();
    if (predecessors.Length == 0 || predecessors.Any(pred => pred.Terminator is not (IrBr or IrCondBr)))
      return false;

    // Error stubs are cold by construction. Other tails need a coldness signal on every incoming edge.
    if (!IsErrorStub(block) && predecessors.Any(pred =>
        pred.Terminator is not IrCondBr conditional
        || ReferenceEquals(conditional.IfTrue, conditional.IfFalse)
        || !ReferenceEquals(ColdCodeOutlining.EqualityColdSuccessor(conditional), block)))
      return false;

    return block.Instructions.All(instruction => IsSupported(instruction)
      && instruction.Users.All(user => ReferenceEquals(user.Parent, block))
      && instruction.Operands.All(operand => operand is not (IrBlockAddress or IrUndef)));
  }

  private static bool IsErrorStub(IrBasicBlock block)
    => block.Instructions is [IrCall { Callee: IrFunction { Name: "rt_error" }, ArgCount: 1 } call, IrUnreachable]
       && call.GetOperand(1) is IrConstantInt { Value: >= int.MinValue and <= int.MaxValue }
       && IrRaise.Code(block) is not null;

  private static bool IsSupported(IrInstruction instruction) => instruction switch {
    IrLoad load => !load.IsDeviceRead,
    IrStore store => !store.IsPackedMode13Write && !store.IsPackedPrivateWrite,
    IrBinary or IrCmp or IrCast or IrGep or IrFarPtr or IrSelect or IrCall or IrRet or IrUnreachable or IrBr => true,
    _ => false,
  };

  private static bool Congruent(IrBasicBlock left, IrBasicBlock right) {
    if (left.Instructions.Count != right.Instructions.Count)
      return false;
    var map = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    if (left.Terminator is IrBr leftBranch && right.Terminator is IrBr rightBranch) {
      if (!ReferenceEquals(leftBranch.Target, rightBranch.Target))
        return false;
      map[leftBranch.Target] = rightBranch.Target;
    }

    // Reuse the IR's instruction/operand equivalence rules, but allow no differing operands.
    for (var i = 0; i < left.Instructions.Count; ++i) {
      var a = left.Instructions[i];
      var b = right.Instructions[i];
      if (!SemanticFunctionMerging.SameInstructionShape(a, b, map) || a.Operands.Count != b.Operands.Count)
        return false;
      for (var operand = 0; operand < a.Operands.Count; ++operand)
        if (!SemanticFunctionMerging.SameOperand(a.GetOperand(operand), b.GetOperand(operand), map))
          return false;
      map[a] = b;
    }
    return true;
  }

  private static void Retarget(IrInstruction terminator, IrBasicBlock from, IrBasicBlock to) {
    switch (terminator) {
      case IrBr branch:
        branch.Target = to;
        break;
      case IrCondBr branch:
        if (ReferenceEquals(branch.IfTrue, from))
          branch.IfTrue = to;
        if (ReferenceEquals(branch.IfFalse, from))
          branch.IfFalse = to;
        break;
    }
  }
}
