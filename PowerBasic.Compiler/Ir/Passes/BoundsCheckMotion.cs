using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0117: merge repeated Error 9 guards and move proven first-entry checks out of loops.</summary>
public static class BoundsCheckMotion {

  private const int _BOUNDS_ERROR = 9;

  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    return IrFunctionPassPipeline.RunStandalone(fn, "bounds-motion", Run);
  }

  /// <summary>Uses the shared analysis cache and invalidates it after each CFG rewrite.</summary>
  public static IrPassResult Run(IrFunction fn, IrAnalysisManager analyses) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(fn, analyses.Function))
      throw new ArgumentException("Analysis manager belongs to a different function.", nameof(analyses));
    if (fn.Entry is null || fn.HasErrorHandler || fn.HasInlineAsm)
      return IrPassResult.Unchanged;

    // Every rewrite changes the CFG. Refresh cached facts before examining another loop.
    var changed = 0;
    while (MergeOne(fn) || HoistOne(analyses)) {
      ++changed;
      analyses.Invalidate(IrPreservedAnalyses.None);
    }
    return changed == 0 ? IrPassResult.Unchanged : IrPassResult.Changed(changed);
  }

  private static bool IsGuard(IrCondBr branch)
    => !ReferenceEquals(branch.IfTrue, branch.IfFalse) && IrRaise.Code(branch.IfTrue) == _BOUNDS_ERROR;

  private static void RemoveGuard(IrCondBr guard) {
    var block = guard.Parent!;
    var next = guard.IfFalse;
    guard.EraseFromParent();
    block.Append(new IrBr(next));
  }

  private static bool MergeOne(IrFunction fn) {
    foreach (var block in fn.Blocks) {
      if (block.Terminator is not IrCondBr guard || !IsGuard(guard))
        continue;

      // A unique predecessor chain is a stronger condition than dominance: each visit
      // must have executed the earlier guard since the last definition of its operands.
      var crossed = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) { block };
      var at = block;
      while (at.Predecessors.ToArray() is [var predecessor] && !crossed.Contains(predecessor)) {
        if (predecessor.Terminator is IrCondBr earlier && IsGuard(earlier)
            && ReferenceEquals(earlier.IfFalse, at)
            && Equivalent(earlier.Condition, guard.Condition, crossed, 0)) {
          RemoveGuard(guard);
          return true;
        }

        crossed.Add(predecessor);
        at = predecessor;
      }
    }
    return false;
  }

  private static bool Equivalent(IrValue first, IrValue second, HashSet<IrBasicBlock> crossed, int depth) {
    if (depth > 8 || !Equals(first.Type, second.Type))
      return false;
    if (ReferenceEquals(first, second))
      return first is not IrInstruction instruction || instruction.Parent is { } parent && !crossed.Contains(parent);
    return (first, second) switch {
      (IrConstantInt a, IrConstantInt b) => a.Value == b.Value,
      (IrCmp a, IrCmp b) when a.Pred == b.Pred && a.Lhs.Type.IsInteger
        => Equivalent(a.Lhs, b.Lhs, crossed, depth + 1) && Equivalent(a.Rhs, b.Rhs, crossed, depth + 1),
      (IrBinary { Op: IrBinaryOp.Or } a, IrBinary { Op: IrBinaryOp.Or } b)
        => Equivalent(a.Lhs, b.Lhs, crossed, depth + 1) && Equivalent(a.Rhs, b.Rhs, crossed, depth + 1),
      (IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } a, IrCast b) when a.Op == b.Op
        => Equivalent(a.Value, b.Value, crossed, depth + 1),
      _ => false,
    };
  }

  private static bool HoistOne(IrAnalysisManager analyses) {
    var dom = analyses.Get(IrAnalyses.Dominators)!;
    foreach (var loop in analyses.Get(IrAnalyses.Loops).Loops) {
      if (loop.Preheader is not { } preheader || loop.Header.IsSourceEmptyLoopHeader
          || loop.Header.Terminator is not IrCondBr entry || !SafePrefix(loop.Header))
        continue;

      // A header guard is reached even when the subsequent loop body does not run.
      if (IsGuard(entry) && loop.Contains(entry.IfFalse)
          && CanMaterialize(entry.Condition, loop, dom, preheader, false, 0)) {
        Hoist(entry, preheader, Materialize(entry.Condition, loop, preheader, null), null);
        return true;
      }

      // For a pretested loop, only an immediate first-body guard is guaranteed on entry.
      var body = entry.IfTrue;
      if (!loop.Contains(body) || loop.Contains(entry.IfFalse) || ReferenceEquals(body, loop.Header)
          || body.Predecessors.ToArray() is not [var pred] || !ReferenceEquals(pred, loop.Header)
          || body.Terminator is not IrCondBr guard || !IsGuard(guard)
          || loop.Contains(guard.IfTrue) || !loop.Contains(guard.IfFalse) || !SafePrefix(body)
          || !CanMaterialize(entry.Condition, loop, dom, preheader, true, 0))
        continue;

      if (CanMaterialize(guard.Condition, loop, dom, preheader, false, 0)) {
        var condition = Materialize(guard.Condition, loop, preheader, null);
        Hoist(guard, preheader, condition, Materialize(entry.Condition, loop, preheader, null));
        return true;
      }

      if (TryWiden(loop, preheader, entry, guard, dom, analyses))
        return true;
    }
    return false;
  }

  private static bool SafePrefix(IrBasicBlock block)
    => !block.IsSourceEmptyLoopHeader && block.Instructions.All(i => i.IsTerminator || i is IrPhi
      || (i is IrCmp { Lhs.Type.IsInteger: true } or IrBinary { Type.IsInteger: true }
          or IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc })
      && IrEffects.ForInstruction(i).CanSpeculate);

  private static bool Available(IrValue value, IrLoopAnalysis.Loop loop, IrDominators dom, IrBasicBlock preheader)
    => value is IrConstantInt or IrArgument
       || value is IrInstruction { Parent: { } parent } && !loop.Contains(parent)
          && dom.Dominates(parent, preheader);

  private static bool CanMaterialize(IrValue value, IrLoopAnalysis.Loop loop, IrDominators dom,
      IrBasicBlock preheader, bool allowInitialPhi, int depth) {
    if (Available(value, loop, dom, preheader))
      return true;
    if (depth > 8 || value is not IrInstruction { Parent: { } parent } || !loop.Contains(parent))
      return false;
    return value switch {
      IrPhi phi when allowInitialPhi && ReferenceEquals(phi.Parent, loop.Header)
        => phi.IncomingFrom(preheader) is { } initial && Available(initial, loop, dom, preheader),
      IrCmp cmp when cmp.Lhs.Type.IsInteger
        => CanMaterialize(cmp.Lhs, loop, dom, preheader, allowInitialPhi, depth + 1)
           && CanMaterialize(cmp.Rhs, loop, dom, preheader, allowInitialPhi, depth + 1),
      IrBinary { Op: IrBinaryOp.Or or IrBinaryOp.And, Type.IsInteger: true } binary
        => CanMaterialize(binary.Lhs, loop, dom, preheader, allowInitialPhi, depth + 1)
           && CanMaterialize(binary.Rhs, loop, dom, preheader, allowInitialPhi, depth + 1),
      IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast
        => CanMaterialize(cast.Value, loop, dom, preheader, allowInitialPhi, depth + 1),
      _ => false,
    };
  }

  private static IrValue Materialize(IrValue value, IrLoopAnalysis.Loop loop, IrBasicBlock preheader,
      IrValue? endpoint) {
    if (value is not IrInstruction { Parent: { } parent } || !loop.Contains(parent))
      return value;
    IrValue Copy(IrValue operand) => Materialize(operand, loop, preheader, endpoint);
    if (value is IrPhi phi)
      return endpoint ?? phi.IncomingFrom(preheader)!;
    IrInstruction clone = value switch {
      IrCmp cmp => new IrCmp(cmp.Pred, Copy(cmp.Lhs), Copy(cmp.Rhs)),
      IrBinary binary => new IrBinary(binary.Op, Copy(binary.Lhs), Copy(binary.Rhs)),
      IrCast cast => new IrCast(cast.Op, Copy(cast.Value), cast.Type),
      _ => throw new InvalidOperationException("Unproven bounds operand"),
    };
    return preheader.InsertBefore(clone, preheader.Terminator!);
  }

  private static void Hoist(IrCondBr guard, IrBasicBlock preheader, IrValue failure, IrValue? enters) {
    if (enters is not null)
      failure = preheader.InsertBefore(new IrBinary(IrBinaryOp.And, enters, failure), preheader.Terminator!);
    var old = (IrBr)preheader.Terminator!;
    var header = old.Target;
    old.EraseFromParent();
    preheader.Append(new IrCondBr(failure, guard.IfTrue, header));
    RemoveGuard(guard);
  }

  private static bool TryWiden(IrLoopAnalysis.Loop loop, IrBasicBlock preheader, IrCondBr entry,
      IrCondBr guard, IrDominators dom, IrAnalysisManager analyses) {
    if (loop.Latches.Count != 1 || entry.Condition is not IrCmp { Lhs: IrPhi counter } test
        || !ReferenceEquals(counter.Parent, loop.Header) || !counter.Type.IsInteger || !counter.Type.Signed
        || counter.Type.Bits is < 2 or > 32 || !Available(test.Rhs, loop, dom, preheader)
        || counter.IncomingFrom(preheader) is not { } start || !Available(start, loop, dom, preheader)
        || counter.IncomingFrom(loop.Latches[0]) is not IrBinary { Op: IrBinaryOp.Add } update
        || !ReferenceEquals(update.Lhs, counter) || update.Rhs is not IrConstantInt step
        || !CanWidenGuard(guard.Condition, counter, loop, dom, preheader)
        || !HasEffectFreeFullCount(loop, entry, guard))
      return false;

    var ascending = test.Pred is IrCmpPred.Slt or IrCmpPred.Sle;
    if (ascending ? step.Value != 1 : step.Value != -1 || test.Pred is not (IrCmpPred.Sgt or IrCmpPred.Sge))
      return false;
    var inclusive = test.Pred is IrCmpPred.Sle or IrCmpPred.Sge;
    if (inclusive) {
      var range = analyses.Get(IrAnalyses.Ranges)?.RangeAt(test.Rhs, preheader) ?? ValueRange.Top;
      var whole = ValueRange.OfType(counter.Type);
      if (range.IsEmpty || (ascending ? range.Hi >= whole.Hi : range.Lo <= whole.Lo))
        return false; // the final increment must not wrap and make the loop run again
    }

    // Strict tests stop one short of the limit; the arithmetic is wrapping but the
    // entry predicate masks the empty-loop case, where that endpoint is immaterial.
    var last = inclusive ? test.Rhs : preheader.InsertBefore(
      new IrBinary(IrBinaryOp.Sub, test.Rhs, new IrConstantInt(counter.Type, step.Value)), preheader.Terminator!);
    var firstFailure = Materialize(guard.Condition, loop, preheader, start);
    var lastFailure = Materialize(guard.Condition, loop, preheader, last);
    var either = preheader.InsertBefore(new IrBinary(IrBinaryOp.Or, firstFailure, lastFailure), preheader.Terminator!);
    Hoist(guard, preheader, either, Materialize(entry.Condition, loop, preheader, null));
    return true;
  }

  private static bool CanWidenGuard(IrValue condition, IrPhi counter, IrLoopAnalysis.Loop loop,
      IrDominators dom, IrBasicBlock preheader) {
    if (condition is IrBinary { Op: IrBinaryOp.Or } pair)
      return IsEndpointComparison(pair.Lhs) && IsEndpointComparison(pair.Rhs);
    return IsEndpointComparison(condition);

    bool IsEndpointComparison(IrValue value)
      => value is IrCmp { Pred: IrCmpPred.Slt or IrCmpPred.Sgt } cmp
         && (ReferenceEquals(cmp.Lhs, counter)
             || cmp.Lhs is IrCast { Op: IrCastOp.SExt } cast && ReferenceEquals(cast.Value, counter)
                && cast.Type.Bits > counter.Type.Bits)
         && Available(cmp.Rhs, loop, dom, preheader);
  }

  private static bool HasEffectFreeFullCount(IrLoopAnalysis.Loop loop, IrCondBr entry, IrCondBr guard)
    => loop.Blocks.All(block => SafePrefix(block)
       && (ReferenceEquals(block.Terminator, entry) || ReferenceEquals(block.Terminator, guard)
           || block.Terminator is IrBr branch && loop.Contains(branch.Target)));
}
