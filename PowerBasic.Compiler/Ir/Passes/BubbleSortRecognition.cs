namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0073 — exact adjacent-swap bubble sort over a complete, ordinary static word array.</summary>
public static class BubbleSortRecognition {

  private sealed record Sort(IrValue Storage, IrType Element, int Count, bool Descend);
  private sealed record Inner(IrPhi Counter, IrCmp Test, IrBinary Limit, IrBinary Next,
    IrBasicBlock Preheader, IrBasicBlock Header, IrBasicBlock Compare, IrBasicBlock Swap, IrBasicBlock Latch);

  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var changed = 0;
    foreach (var function in module.Functions.ToList()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList()) {
        if (header.Parent is null || CountedLoop.Match(function, header) is not { } loop
            || !TryMatch(function, loop, out var sort))
          continue;
        Rewrite(module, function, loop, sort);
        ++changed;
      }
    }
    return changed;
  }

  private static bool TryMatch(IrFunction function, CountedLoop loop, out Sort sort) {
    sort = null!;
    if (loop.Trips is < 1 or >= short.MaxValue || !loop.Counter.Type.Equals(IrType.I16)
        || loop.Preheader.Terminator is not IrBr entry || !ReferenceEquals(entry.Target, loop.Header)
        || !loop.TryConstantProgression(out var start, out var step) || !start.IsZero || step.Value != 1
        || loop.Exit.Phis.Any() || loop.Region.Any(function.AddressTakenBlocks().Contains)
        || loop.Region.Any(block => block.IsSourceEmptyLoopHeader)
        || !loop.RunsItsFullCount(function))
      return false;
    var count = (int)loop.Trips + 1;
    if (!TryInner(loop, count, out var inner)
        || !TrySwap(function, inner, count, out sort, out var work))
      return false;

    work.UnionWith([loop.Counter, loop.Test, (IrInstruction)loop.Counter.IncomingFrom(loop.Latch)!,
      inner.Counter, inner.Test, inner.Limit, inner.Next]);
    foreach (var block in loop.Region) {
      if (block.Predecessors.Any(pred => !loop.Region.Contains(pred)
          && !(ReferenceEquals(block, loop.Header) && ReferenceEquals(pred, loop.Preheader))))
        return false;
      if (block.Terminator is not { } terminator)
        return false;
      work.Add(terminator);
      foreach (var instruction in block.Instructions)
        if (!instruction.Type.IsVoid && instruction.Users.Any(user =>
            user.Parent is not { } parent || !loop.Region.Contains(parent)))
          return false;
    }
    return loop.Region.SelectMany(block => block.Instructions).All(work.Contains);
  }

  private static bool TryInner(CountedLoop outer, int count, out Inner inner) {
    inner = null!;
    var preheader = ((IrCondBr)outer.Header.Terminator!).IfTrue;
    if (preheader.Terminator is not IrBr enter)
      return false;
    var header = enter.Target;
    if (header.Terminator is not IrCondBr { Condition: IrCmp test } branch
        || !ReferenceEquals(branch.IfFalse, outer.Latch)
        || test.Lhs is not IrPhi counter || !ReferenceEquals(counter.Parent, header)
        || !counter.Type.Equals(IrType.I16)
        || counter.IncomingFrom(preheader) is not IrConstantInt { IsZero: true }
        || test.Rhs is not IrBinary { Op: IrBinaryOp.Sub, Lhs: IrConstantInt bound } limit
        || !ReferenceEquals(limit.Rhs, outer.Counter)
        || !(test.Pred == IrCmpPred.Sle && bound.Value == count - 2
          || test.Pred == IrCmpPred.Slt && bound.Value == count - 1))
      return false;
    var compare = branch.IfTrue;
    if (compare.Terminator is not IrCondBr decision || decision.IfTrue.Terminator is not IrBr afterSwap)
      return false;
    var swap = decision.IfTrue;
    var latch = decision.IfFalse;
    if (!ReferenceEquals(afterSwap.Target, latch)
        || latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header)
        || counter.IncomingFrom(latch) is not IrBinary { Op: IrBinaryOp.Add } next
        || !ReferenceEquals(next.Lhs, counter) || next.Rhs is not IrConstantInt { Value: 1 }
        || !ReferenceEquals(next.Parent, latch)
        || !outer.Region.SetEquals([outer.Header, preheader, header, compare, swap, latch, outer.Latch])
        || outer.Region.Count != 7)
      return false;
    inner = new(counter, test, limit, next, preheader, header, compare, swap, latch);
    return true;
  }

  private static bool TrySwap(IrFunction function, Inner inner, int count, out Sort sort,
      out HashSet<IrInstruction> work) {
    sort = null!;
    work = new(ReferenceEqualityComparer.Instance);
    if (inner.Compare.Terminator is not IrCondBr { Condition: IrCmp condition }
        || condition.Lhs is not IrLoad left || condition.Rhs is not IrLoad right
        || left.IsDeviceRead || right.IsDeviceRead
        || left.Pointer is not IrGep a || right.Pointer is not IrGep b
        || !ReferenceEquals(a.BasePtr, b.BasePtr)
        || !ReferenceEquals(a.ByteOffset, inner.Counter)
        || b.ByteOffset is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } offset
        || !ReferenceEquals(offset.Lhs, inner.Counter)
        || a.ElementType is not { IsInteger: true, Bits: 16 } element
        || !Equals(b.ElementType, element) || !Equals(left.Type, element) || !Equals(right.Type, element))
      return false;
    if (!IsStorage(function, a.BasePtr, element, count))
      return false;
    var descend = condition.Pred == (element.IsUnsigned ? IrCmpPred.Ult : IrCmpPred.Slt);
    if (!descend && condition.Pred != (element.IsUnsigned ? IrCmpPred.Ugt : IrCmpPred.Sgt))
      return false;
    if (inner.Swap.Instructions is not [IrStore first, IrStore second, IrBr]
        || !ReferenceEquals(first.Pointer, a) || !ReferenceEquals(first.Value, right)
        || !ReferenceEquals(second.Pointer, b) || !ReferenceEquals(second.Value, left))
      return false;
    work.UnionWith([condition, left, right, a, b, offset, first, second]);
    sort = new(a.BasePtr, element, count, descend);
    return true;
  }

  private static bool IsStorage(IrFunction function, IrValue storage, IrType element, int count)
    => storage switch {
      IrAlloca slot => ReferenceEquals(slot.Parent, function.Entry)
        && slot.Count == count && Equals(slot.Allocated, element),
      IrGlobalVariable { Bytes: null, FloatingValues: null } global =>
        global.Count == count && Equals(global.ValueType, element),
      _ => false,
    };

  private static void Rewrite(IrModule module, IrFunction function, CountedLoop loop, Sort sort) {
    loop.Preheader.Terminator!.EraseFromParent();
    var builder = new IrBuilder(loop.Preheader);
    NumericArrayIdiomRuntime.EmitHeader(module, builder, sort.Storage, sort.Element, sort.Count);
    NumericArrayIdiomRuntime.Store(module, builder, "rt_num_desc",
      new IrConstantInt(IrType.I8, sort.Descend ? 1 : 0), IrType.I8);
    builder.Call(IrType.Void, NumericArrayIdiomRuntime.Declare(module, "rt_array_sort_num", IrType.Void));
    builder.Br(loop.Exit);
    foreach (var block in loop.Region.ToList())
      function.RemoveBlock(block);
  }
}
