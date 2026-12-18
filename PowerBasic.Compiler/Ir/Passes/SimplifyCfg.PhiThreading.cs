namespace PowerBasic.Compiler.Ir.Passes;

public static partial class SimplifyCfg {

  private const int _THREADING_BUDGET = 16;
  private const int _MAX_EDGE_COPIES = 4;

  private static int ThreadBranchesThroughPhis(IrFunction fn, ref int budget, ref bool changed) {
    var threaded = 0;
    var addressed = fn.AddressTakenBlocks();
    foreach (var block in fn.Blocks.ToList()) {
      if (block.Terminator is not IrCondBr branch || !block.Phis.Any()
          || branch.Condition is not IrInstruction decision || !ReferenceEquals(decision.Parent, block)
          || addressed.Contains(block) || block.IsSourceEmptyLoopHeader
          || addressed.Contains(branch.IfTrue) || addressed.Contains(branch.IfFalse)
          || Reaches(branch.IfTrue, block) || Reaches(branch.IfFalse, block))
        continue;

      foreach (var pred in block.Predecessors.ToList()) {
        if (pred.Terminator is not (IrBr or IrCondBr or IrSwitch))
          continue;
        if (!TryThreadEdge(fn, block, branch, pred, ref budget))
          continue;
        ++threaded;
        changed = true;
      }
    }
    return threaded;
  }

  private static bool TryThreadEdge(
      IrFunction fn, IrBasicBlock block, IrCondBr branch, IrBasicBlock pred, ref int budget) {
    var values = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
    var copies = new List<IrInstruction>();
    try {
      if (!TrySpecialize(block, pred, values, copies)
          || values.GetValueOrDefault(branch.Condition, branch.Condition) is not IrConstantInt condition)
        return false;

      var target = condition.IsZero ? branch.IfFalse : branch.IfTrue;
      if (ReferenceEquals(target, pred) || ReferenceEquals(target, fn.Entry))
        return false;
      if (!TryRepairUses(block, target, out var directUses))
        return false;
      if (!TryMapSuccessorPhis(block, target, values, out var translated))
        return false;

      // A conditional predecessor may already have an edge to the selected target, with different
      // phi inputs. Keep the two paths distinct; also never execute copied work on its other edges.
      var split = pred.Successors.Any(s => ReferenceEquals(s, target))
        || (copies.Count > 0 && pred.Terminator is not IrBr);
      var cost = copies.Count + (split ? 1 : 0);
      if (cost > budget || copies.Count > _MAX_EDGE_COPIES)
        return false;

      var edge = split ? fn.CreateBlock($"phi.thread.{block.ProfileId}.{pred.ProfileId}") : pred;
      if (split) {
        foreach (var copy in copies)
          edge.Append(copy);
        edge.Append(new IrBr(target));
        RetargetThreadEdge(pred.Terminator!, block, edge);
      } else {
        foreach (var copy in copies)
          pred.InsertBefore(copy, pred.Terminator!);
        RetargetThreadEdge(pred.Terminator!, block, target);
      }

      foreach (var (phi, value) in translated)
        phi.AddIncoming(value, edge);
      foreach (var (value, users) in directUses) {
        var merge = target.AppendPhi(new IrPhi(value.Type) { FastMathFlags = value.FastMathFlags });
        merge.AddIncoming(value, block);
        merge.AddIncoming(values[value], edge);
        foreach (var user in users)
          user.ReplaceOperand(value, merge);
      }
      foreach (var phi in block.Phis)
        phi.RemoveIncoming(pred);

      budget -= cost;
      return true;
    } finally {
      // Detached copies participate in use-lists too. A declined candidate must leave no users behind.
      for (var i = copies.Count - 1; i >= 0; --i)
        if (copies[i].Parent is null)
          copies[i].DropOperandUses();
    }
  }

  private static bool TrySpecialize(
      IrBasicBlock block, IrBasicBlock pred, Dictionary<IrValue, IrValue> values,
      List<IrInstruction> copies) {
    // All phi operands refer to the incoming edge, not to the result of another phi in this block.
    foreach (var phi in block.Phis) {
      if (phi.IncomingFrom(pred) is not { } incoming
          || incoming is IrInstruction inst && ReferenceEquals(inst.Parent, block))
        return false;
      values.Add(phi, incoming);
    }

    IrValue Map(IrValue value) => values.GetValueOrDefault(value, value);
    Func<IrValue, IrValue> map = Map;
    foreach (var inst in block.Instructions) {
      if (inst is IrPhi || inst.IsTerminator)
        continue;
      if (inst.Operands.Any(op => op is IrInstruction local && ReferenceEquals(local.Parent, block)
          && !values.ContainsKey(op)))
        return false;
      if (inst is IrSelect select && Map(select.Condition) is IrConstantInt condition) {
        values.Add(inst, Map(condition.IsZero ? select.IfFalse : select.IfTrue));
        continue;
      }
      if (IrCloner.CloneScalar(inst, map) is not { } copy)
        return false;                                // memory, calls and allocation are not speculated
      copy.FastMathFlags = inst.FastMathFlags;
      if (!IsPotentialSignedDivideTrap(copy) && IrConstFold.TryFold(copy) is { } constant) {
        copy.DropOperandUses();
        values.Add(inst, constant);
      } else {
        copies.Add(copy);                            // includes operations the folder cannot safely evaluate
        values.Add(inst, copy);
        if (copies.Count > _MAX_EDGE_COPIES)
          return false;
      }
    }
    return true;
  }

  // A signed division/remainder with a zero divisor or an unrepresentable signed quotient may trap.
  // Check the typed patterns, not their spelling, before asking the shared constant folder.
  private static bool IsPotentialSignedDivideTrap(IrInstruction inst) {
    if (inst is not IrBinary { Op: IrBinaryOp.SDiv or IrBinaryOp.SRem, Lhs: IrConstantInt left,
        Rhs: IrConstantInt right })
      return false;
    var minimum = inst.Type.Bits == 64 ? long.MinValue : -(1L << (inst.Type.Bits - 1));
    return right.IsZero || (IrConstFold.Wrap(left.Value, left.Type) == minimum
      && IrConstFold.Wrap(right.Value, right.Type) == -1);
  }

  private static bool TryRepairUses(
      IrBasicBlock block, IrBasicBlock target,
      out List<(IrInstruction Value, List<IrInstruction> Users)> directUses) {
    directUses = [];
    foreach (var value in block.Instructions) {
      if (value.IsTerminator)
        continue;
      var users = new List<IrInstruction>();
      foreach (var user in value.Users) {
        if (ReferenceEquals(user.Parent, block))
          continue;
        if (user.Parent is not { } parent || !block.Successors.Contains(parent))
          return false;                             // general escaping definitions need SSA reconstruction
        if (user is IrPhi phi) {
          if (Enumerable.Range(0, phi.IncomingBlocks.Count).Any(i =>
              ReferenceEquals(phi.GetOperand(i), value) && !ReferenceEquals(phi.IncomingBlocks[i], block)))
            return false;
          continue;
        }

        // If a successor has only the join as predecessor, a new phi there can preserve its direct
        // uses. The untaken successor stays dominated by the join: no other path reaches it.
        if (parent.Predecessors.Any(p => !ReferenceEquals(p, block)))
          return false;
        if (ReferenceEquals(parent, target))
          users.Add(user);
      }
      if (users.Count > 0)
        directUses.Add((value, users));
    }
    return true;
  }

  private static bool TryMapSuccessorPhis(
      IrBasicBlock block, IrBasicBlock target, IReadOnlyDictionary<IrValue, IrValue> values,
      out List<(IrPhi Phi, IrValue Value)> translated) {
    translated = [];
    foreach (var phi in target.Phis) {
      if (phi.IncomingFrom(block) is not { } value)
        return false;
      if (value is IrInstruction inst && ReferenceEquals(inst.Parent, block) && !values.ContainsKey(value))
        return false;
      translated.Add((phi, values.GetValueOrDefault(value, value)));
    }
    return true;
  }

  private static void RetargetThreadEdge(IrInstruction terminator, IrBasicBlock from, IrBasicBlock to) {
    if (terminator is not IrSwitch dispatch) {
      Retarget(terminator, from, to);
      return;
    }

    // All switch labels from this predecessor have the same phi input (phis are indexed by block).
    var replacement = new IrSwitch(dispatch.Condition,
      ReferenceEquals(dispatch.DefaultTarget, from) ? to : dispatch.DefaultTarget);
    foreach (var (value, target) in dispatch.Cases)
      replacement.AddCase(value, ReferenceEquals(target, from) ? to : target);
    var parent = dispatch.Parent!;
    dispatch.EraseFromParent();
    parent.Append(replacement);
  }
}
