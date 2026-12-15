namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>The associative integer combining operation of a loop-carried reduction.</summary>
public enum IrReductionKind {
  Add, Multiply, And, Or, Xor, SignedMin, SignedMax, UnsignedMin, UnsignedMax,
}

/// <summary>A recognized SSA fold, not a proof that the surrounding loop may be reordered.</summary>
public sealed record IrReduction(
  IrLoopAnalysis.Loop Loop,
  IrPhi Accumulator,
  IrInstruction Update,
  IrValue InitialValue,
  IrValue Input,
  IrReductionKind Kind,
  IrConstantInt Identity);

/// <summary>O0119 — classifies integer reductions in the shared natural-loop forest without editing IR.</summary>
public sealed class IrReductionAnalysis {

  private readonly Dictionary<IrPhi, IrReduction> _byPhi = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrLoopAnalysis.Loop, IReadOnlyList<IrReduction>> _byLoop =
    new(ReferenceEqualityComparer.Instance);

  internal IrReductionAnalysis(IrLoopAnalysis loops, IrDominators? dominators) {
    if (dominators is null)
      return;
    foreach (var loop in loops.Loops) {
      var reductions = new List<IrReduction>();
      if (loop.UniqueEnteringBlock is { } entry && loop.Latches.Count == 1)
        foreach (var phi in loop.Header.Phis)
          if (TryMatch(loop, entry, loop.Latches[0], phi, dominators) is { } reduction) {
            reductions.Add(reduction);
            this._byPhi.Add(phi, reduction);
          }
      this._byLoop.Add(loop, reductions.AsReadOnly());
    }
  }

  /// <summary>Returns the reduction carried by the phi, if recognized.</summary>
  public IrReduction? ReductionFor(IrPhi phi) {
    ArgumentNullException.ThrowIfNull(phi);
    return this._byPhi.GetValueOrDefault(phi);
  }

  /// <summary>Returns the recognized reductions of a natural loop in header-phi order.</summary>
  public IReadOnlyList<IrReduction> ReductionsFor(IrLoopAnalysis.Loop loop) {
    ArgumentNullException.ThrowIfNull(loop);
    return this._byLoop.GetValueOrDefault(loop) ?? [];
  }

  private static IrReduction? TryMatch(IrLoopAnalysis.Loop loop, IrBasicBlock entry, IrBasicBlock latch,
      IrPhi phi, IrDominators dominators) {
    if (!phi.Type.IsInteger || phi.Type.Bits is < 1 or > 64 || phi.IncomingBlocks.Count != 2
        || phi.IncomingFrom(entry) is not { } initial || !initial.Type.SameStorage(phi.Type)
        || phi.IncomingFrom(latch) is not IrInstruction { Parent: { } updateBlock } update
        || !loop.Contains(updateBlock) || !update.Type.SameStorage(phi.Type))
      return null;

    IrValue? input;
    IrReductionKind? kind;
    IrCmp? compare = null;
    IrInstruction? choice = null;
    switch (update) {
      case IrBinary binary:
        input = OtherOperand(binary.Lhs, binary.Rhs, phi);
        kind = binary.Op switch {
          IrBinaryOp.Add => IrReductionKind.Add,
          IrBinaryOp.Mul => IrReductionKind.Multiply,
          IrBinaryOp.And => IrReductionKind.And,
          IrBinaryOp.Or => IrReductionKind.Or,
          IrBinaryOp.Xor => IrReductionKind.Xor,
          _ => null,
        };
        break;
      case IrSelect { Condition: IrCmp condition } select:
        compare = condition;
        choice = select;
        input = OtherOperand(select.IfTrue, select.IfFalse, phi);
        kind = Extremum(compare, phi, input, ReferenceEquals(select.IfTrue, input));
        break;
      case IrPhi merge when TryConditionalMerge(loop, merge, dominators) is { } conditional:
        compare = conditional.Compare;
        choice = conditional.Branch;
        input = OtherOperand(conditional.IfTrue, conditional.IfFalse, phi);
        kind = Extremum(compare, phi, input, ReferenceEquals(conditional.IfTrue, input));
        break;
      default:
        return null;
    }

    if (kind is null || input is null || !input.Type.SameStorage(phi.Type) || DependsOn(input, phi, loop))
      return null;
    if (phi.Users.Any(user => IsInside(user, loop) && !ReferenceEquals(user, update)
          && !ReferenceEquals(user, compare))
        || update.Users.Any(user => IsInside(user, loop) && !ReferenceEquals(user, phi))
        || (compare is not null && (!IsInside(compare, loop)
          || compare.Users.Any(user => !ReferenceEquals(user, choice)))))
      return null;

    return new(loop, phi, update, initial, input, kind.Value, Identity(phi.Type, kind.Value));
  }

  private static IrValue? OtherOperand(IrValue left, IrValue right, IrPhi accumulator) =>
    (ReferenceEquals(left, accumulator), ReferenceEquals(right, accumulator)) switch {
      (true, false) => right,
      (false, true) => left,
      _ => null,
    };

  private static IrReductionKind? Extremum(IrCmp compare, IrPhi phi, IrValue? input, bool takesInputOnTrue) {
    if (input is null || !ReferenceEquals(OtherOperand(compare.Lhs, compare.Rhs, phi), input))
      return null;
    var signed = compare.Pred is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge;
    if (!signed && compare.Pred is not (IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Ugt or IrCmpPred.Uge))
      return null;
    var isLess = compare.Pred is IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Ult or IrCmpPred.Ule;
    var inputIsLessOnTrue = isLess == ReferenceEquals(compare.Lhs, input);
    var minimum = inputIsLessOnTrue == takesInputOnTrue;
    return (signed, minimum) switch {
      (true, true) => IrReductionKind.SignedMin,
      (true, false) => IrReductionKind.SignedMax,
      (false, true) => IrReductionKind.UnsignedMin,
      _ => IrReductionKind.UnsignedMax,
    };
  }

  private sealed record ConditionalMerge(IrCmp Compare, IrCondBr Branch, IrValue IfTrue, IrValue IfFalse);

  private static ConditionalMerge? TryConditionalMerge(IrLoopAnalysis.Loop loop, IrPhi merge,
      IrDominators dominators) {
    if (merge.Parent is not { } join || ReferenceEquals(join, loop.Header) || merge.IncomingBlocks.Count != 2
        || dominators.ImmediateDominatorOf(join) is not { } split || !loop.Contains(split)
        || split.Terminator is not IrCondBr { Condition: IrCmp compare } branch)
      return null;

    var truePred = ArmPredecessor(loop, split, branch.IfTrue, join);
    var falsePred = ArmPredecessor(loop, split, branch.IfFalse, join);
    if (truePred is null || falsePred is null || ReferenceEquals(truePred, falsePred)
        || join.Predecessors.Count() != 2 || merge.IncomingFrom(truePred) is not { } ifTrue
        || merge.IncomingFrom(falsePred) is not { } ifFalse)
      return null;
    return new(compare, branch, ifTrue, ifFalse);
  }

  private static IrBasicBlock? ArmPredecessor(IrLoopAnalysis.Loop loop, IrBasicBlock split,
      IrBasicBlock target, IrBasicBlock join) {
    if (ReferenceEquals(target, join))
      return split;
    if (!loop.Contains(target) || ReferenceEquals(target, split)
        || target.Terminator is not IrBr branch || !ReferenceEquals(branch.Target, join)
        || target.Predecessors.Count() != 1 || !ReferenceEquals(target.Predecessors.First(), split))
      return null;
    return target;
  }

  private static IrConstantInt Identity(IrType type, IrReductionKind kind) {
    var signBit = 1L << (type.Bits - 1);
    return new(type, kind switch {
      IrReductionKind.Multiply => 1,
      IrReductionKind.And or IrReductionKind.UnsignedMin => -1,
      IrReductionKind.SignedMin => unchecked(signBit - 1),
      IrReductionKind.SignedMax => unchecked(-signBit),
      _ => 0,
    });
  }

  private static bool IsInside(IrInstruction instruction, IrLoopAnalysis.Loop loop) =>
    instruction.Parent is { } block && loop.Contains(block);

  private static bool DependsOn(IrValue value, IrPhi accumulator, IrLoopAnalysis.Loop loop) {
    var pending = new Stack<IrValue>([value]);
    var seen = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    while (pending.TryPop(out var current)) {
      if (ReferenceEquals(current, accumulator))
        return true;
      if (!seen.Add(current) || current is not IrInstruction instruction || !IsInside(instruction, loop))
        continue;
      foreach (var operand in instruction.Operands)
        pending.Push(operand);
    }
    return false;
  }
}
