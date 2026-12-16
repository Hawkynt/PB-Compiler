namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// O0261 — conservative proof that control returns to the caller. Unlike mod/ref, termination
/// starts unknown: a cycle cannot establish its own proof merely by having no effects.
/// </summary>
internal static class IrTerminationAnalysis {

  private const IrEffectKind _NON_RETURNING_EFFECTS =
    IrEffectKind.MayBlock | IrEffectKind.MayTrap | IrEffectKind.MayThrow;

  internal static HashSet<IrFunction> Compute(IrModule module) {
    var proven = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
    var candidates = new Dictionary<IrFunction, HashSet<IrFunction>>(ReferenceEqualityComparer.Instance);
    foreach (var function in module.Functions) {
      if (function.IsDeclaration) {
        // Only the checked discardable external contracts establish a returning operation.
        if (IrEffects.ForCall(function).CanDiscard)
          proven.Add(function);
      } else if (TryGetDependencies(function) is { } dependencies) {
        candidates.Add(function, dependencies);
      }
    }

    // Least fixpoint: a caller enters the set only after every dependency is proven.
    // Self edges are removed only by the independent ranking proof below.
    for (var changed = true; changed;) {
      changed = false;
      foreach (var (function, dependencies) in candidates)
        if (!proven.Contains(function) && dependencies.All(proven.Contains))
          changed |= proven.Add(function);
    }
    return proven;
  }

  private static HashSet<IrFunction>? TryGetDependencies(IrFunction function) {
    if (function.HasErrorHandler || function.HasInlineAsm || function.Entry is not { } entry)
      return null;

    var reachable = GetReachable(entry);
    var dependencies = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
    var recursiveCalls = new List<IrCall>();
    foreach (var block in reachable) {
      if (!ReferenceEquals(block.Parent, function)
          || block.Terminator is not (IrRet or IrBr or IrCondBr or IrSwitch))
        return null;
      foreach (var instruction in block.Instructions) {
        if (instruction is IrCall call) {
          if (call.Callee is not IrFunction callee)
            return null;
          if (ReferenceEquals(callee, function))
            recursiveCalls.Add(call);
          else
            dependencies.Add(callee);
        } else if ((IrEffects.ForInstruction(instruction).Effects & _NON_RETURNING_EFFECTS) != 0) {
          return null;
        }
      }
    }

    if (recursiveCalls.Count != 0 && !HasDecreasingMeasure(entry, recursiveCalls))
      return null;
    return HasFiniteControlFlow(function, reachable) ? dependencies : null;
  }

  private static HashSet<IrBasicBlock> GetReachable(IrBasicBlock start) {
    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrBasicBlock>();
    pending.Push(start);
    while (pending.TryPop(out var block)) {
      if (!seen.Add(block))
        continue;
      foreach (var successor in block.Successors)
        pending.Push(successor);
    }
    return seen;
  }

  private static bool HasFiniteControlFlow(IrFunction function, HashSet<IrBasicBlock> reachable) {
    var boundedEdges = new HashSet<(IrBasicBlock From, IrBasicBlock To)>();
    if (IsAcyclic(reachable, boundedEdges))
      return true;

    var analyses = new IrAnalysisManager(function);
    var loops = analyses.Get(IrAnalyses.Loops);
    var evolution = analyses.Get(IrAnalyses.ScalarEvolution);
    foreach (var loop in loops.Loops) {
      // The scalar-evolution domain models these widths exactly. All loop entries must go
      // through the header, and the sole latch must advance the recurrence on every backedge.
      if (loop.Header.Terminator is not IrCondBr { Condition: IrCmp comparison }
          || comparison.Lhs.Type.Bits is not (8 or 16 or 32 or 64)
          || loop.UniqueEnteringBlock is null
          || loop.Latches.Count != 1
          || evolution.ExactTripCount(loop) is null)
        continue;
      boundedEdges.Add((loop.Latches[0], loop.Header));
    }

    // Natural loops do not include irreducible cycles. Removing only proven bounded backedges
    // must leave a DAG, otherwise an execution could still cycle without consuming a measure.
    return IsAcyclic(reachable, boundedEdges);
  }

  private static bool IsAcyclic(HashSet<IrBasicBlock> blocks,
      HashSet<(IrBasicBlock From, IrBasicBlock To)> boundedEdges) {
    var incoming = blocks.ToDictionary(block => block, _ => 0);
    foreach (var block in blocks)
      foreach (var successor in block.Successors)
        if (!boundedEdges.Contains((block, successor)))
          ++incoming[successor];

    var ready = new Queue<IrBasicBlock>(blocks.Where(block => incoming[block] == 0));
    var visited = 0;
    while (ready.TryDequeue(out var block)) {
      ++visited;
      foreach (var successor in block.Successors)
        if (!boundedEdges.Contains((block, successor)) && --incoming[successor] == 0)
          ready.Enqueue(successor);
    }
    return visited == blocks.Count;
  }

  private static bool HasDecreasingMeasure(IrBasicBlock entry, List<IrCall> calls) {
    if (entry.Terminator is not IrCondBr { Condition: IrCmp comparison } branch
        || comparison.Lhs is not IrArgument parameter
        || parameter.Type.Bits is not (8 or 16 or 32 or 64)
        || !parameter.Type.IsInteger
        || comparison.Rhs is not IrConstantInt limit
        || !Equals(limit.Type, parameter.Type))
      return false;

    // Normalize the common positive and base-case guards. On the recursive edge the
    // selected signed/unsigned interpretation of n is >= 1, so n - 1 cannot wrap.
    var positiveOnTrue = comparison.Pred switch {
      IrCmpPred.Sgt or IrCmpPred.Ugt when limit.Value is 0 or 1 => true,
      IrCmpPred.Sge or IrCmpPred.Uge when limit.Value == 1 => true,
      IrCmpPred.Sle or IrCmpPred.Ule when limit.Value is 0 or 1 => false,
      IrCmpPred.Slt or IrCmpPred.Ult when limit.Value == 1 => false,
      _ => (bool?)null,
    };
    if (positiveOnTrue is null)
      return false;

    var basePath = GetReachable(positiveOnTrue.Value ? branch.IfFalse : branch.IfTrue);
    foreach (var call in calls) {
      if (call.Parent is not { } block || ReferenceEquals(block, entry) || basePath.Contains(block)
          || parameter.Index >= call.ArgCount)
        return false;
      if (call.GetOperand(parameter.Index + 1) is not IrBinary update
          || !Equals(update.Type, parameter.Type)
          || !ReferenceEquals(update.Lhs, parameter)
          || update.Rhs is not IrConstantInt step
          || !Equals(step.Type, parameter.Type)
          || !(update.Op == IrBinaryOp.Sub && step.Value == 1
               || update.Op == IrBinaryOp.Add && step.Value == -1))
        return false;
    }
    return true;
  }
}
