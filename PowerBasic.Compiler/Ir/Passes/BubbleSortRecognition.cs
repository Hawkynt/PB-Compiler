namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0073 — exact adjacent-swap bubble and insertion sort over a complete, ordinary static word array.</summary>
public static class BubbleSortRecognition {

  private sealed record Sort(IrValue Storage, IrType Element, int Count, bool Descend);
  private sealed record Inner(IrPhi Counter, IrCmp Test, IrBinary? Limit, IrBinary Next,
    IrBasicBlock Compare, IrBasicBlock Swap, int LeftDelta, int RightDelta, bool SwapOnTrue);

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
        || !loop.TryConstantProgression(out var start, out var step) || start.Value is not (0 or 1) || step.Value != 1
        || loop.Exit.Phis.Any() || loop.Region.Any(function.AddressTakenBlocks().Contains)
        || loop.Region.Any(block => block.IsSourceEmptyLoopHeader)
        || !loop.RunsItsFullCount(function))
      return false;
    var count = (int)loop.Trips + 1;
    if (!TryInner(loop, count, insertion: start.Value == 1, out var inner)
        || !TrySwap(function, inner, count, out sort, out var work))
      return false;

    work.UnionWith([loop.Counter, loop.Test, (IrInstruction)loop.Counter.IncomingFrom(loop.Latch)!,
      inner.Counter, inner.Test, inner.Next]);
    if (inner.Limit is { } limit)
      work.Add(limit);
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

  private static bool TryInner(CountedLoop outer, int count, bool insertion, out Inner inner) {
    inner = null!;
    var first = ((IrCondBr)outer.Header.Terminator!).IfTrue;
    var preheader = first.Terminator is IrBr ? first : outer.Header;
    var header = first.Terminator is IrBr enter ? enter.Target : first;
    var bridges = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    if (header.Terminator is not IrCondBr { Condition: IrCmp test } branch
        || !outer.TryFollowEmpty(header, branch.IfFalse, bridges, out var innerExit, out _)
        || !ReferenceEquals(innerExit, outer.Latch)
        || test.Lhs is not IrPhi counter || !ReferenceEquals(counter.Parent, header)
        || !counter.Type.Equals(IrType.I16)
        || !MatchInnerBounds(outer, count, insertion, counter, preheader, test, out var limit))
      return false;
    if (!outer.TryFollowEmpty(header, branch.IfTrue, bridges, out var compare, out _)
        || compare.Terminator is not IrCondBr decision
        || !outer.TryFollowEmpty(compare, decision.IfTrue, bridges, out var trueTarget, out _)
        || !outer.TryFollowEmpty(compare, decision.IfFalse, bridges, out var falseTarget, out _))
      return false;
    var swapOnTrue = trueTarget.Instructions.OfType<IrStore>().Any();
    var swap = swapOnTrue ? trueTarget : falseTarget;
    var ordered = swapOnTrue ? falseTarget : trueTarget;
    if (swap.Terminator is not IrBr afterSwap
        || !outer.TryFollowEmpty(swap, afterSwap.Target, bridges, out var latch, out _))
      return false;
    if ((!ReferenceEquals(ordered, latch)
          && !(insertion && ReferenceEquals(ordered, outer.Latch)))
        || latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header)
        || counter.IncomingFrom(latch) is not IrBinary { Op: IrBinaryOp.Add } next
        || !ReferenceEquals(next.Lhs, counter) || next.Rhs is not IrConstantInt step
        || step.Value != (insertion ? -1 : 1)
        || !ReferenceEquals(next.Parent, latch)
        || ReferenceEquals(swap, ordered))
      return false;
    var required = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) {
      outer.Header, preheader, header, compare, swap, latch, outer.Latch,
    };
    if (required.Count != (ReferenceEquals(preheader, outer.Header) ? 6 : 7)
        || required.Overlaps(bridges))
      return false;
    required.UnionWith(bridges);
    if (!outer.Region.SetEquals(required))
      return false;
    inner = new(counter, test, limit, next, compare, swap, insertion ? -1 : 0, insertion ? 0 : 1, swapOnTrue);
    return true;
  }

  private static bool MatchInnerBounds(CountedLoop outer, int count, bool insertion, IrPhi counter,
      IrBasicBlock preheader, IrCmp test, out IrBinary? limit) {
    limit = null;
    if (insertion)
      return ReferenceEquals(counter.IncomingFrom(preheader), outer.Counter)
        && test.Rhs is IrConstantInt end
        && (test.Pred == IrCmpPred.Sge && end.Value == 1
          || test.Pred == IrCmpPred.Sgt && end.IsZero);
    if (counter.IncomingFrom(preheader) is not IrConstantInt { IsZero: true }
        || test.Rhs is not IrBinary { Op: IrBinaryOp.Sub, Lhs: IrConstantInt bound } difference
        || !ReferenceEquals(difference.Rhs, outer.Counter)
        || !(test.Pred == IrCmpPred.Sle && bound.Value == count - 2
          || test.Pred == IrCmpPred.Slt && bound.Value == count - 1))
      return false;
    limit = difference;
    return true;
  }

  private static bool TrySwap(IrFunction function, Inner inner, int count, out Sort sort,
      out HashSet<IrInstruction> work) {
    sort = null!;
    work = new(ReferenceEqualityComparer.Instance);
    if (inner.Compare.Terminator is not IrCondBr { Condition: IrCmp condition }
        || condition.Lhs is not IrLoad left || condition.Rhs is not IrLoad right
        || !ReferenceEquals(left.Parent, inner.Compare) || !ReferenceEquals(right.Parent, inner.Compare)
        || left.IsDeviceRead || right.IsDeviceRead
        || left.Pointer is not IrGep a || right.Pointer is not IrGep b
        || !ReferenceEquals(a.BasePtr, b.BasePtr)
        || left.Type is not { IsInteger: true, Bits: 16 } element
        || !Equals(right.Type, element)
        || !StaticArrayIndex.Matches(a, inner.Counter, element, inner.LeftDelta, work)
        || !StaticArrayIndex.Matches(b, inner.Counter, element, inner.RightDelta, work))
      return false;
    if (!IsStorage(function, a.BasePtr, element, count))
      return false;
    var predicate = inner.SwapOnTrue ? condition.Pred : condition.Pred switch {
      IrCmpPred.Sle => IrCmpPred.Sgt, IrCmpPred.Slt => IrCmpPred.Sge,
      IrCmpPred.Sge => IrCmpPred.Slt, IrCmpPred.Sgt => IrCmpPred.Sle,
      IrCmpPred.Ule => IrCmpPred.Ugt, IrCmpPred.Ult => IrCmpPred.Uge,
      IrCmpPred.Uge => IrCmpPred.Ult, IrCmpPred.Ugt => IrCmpPred.Ule,
      _ => condition.Pred,
    };
    var descend = element.IsUnsigned
      ? predicate is IrCmpPred.Ult or IrCmpPred.Ule
      : predicate is IrCmpPred.Slt or IrCmpPred.Sle;
    var ascend = element.IsUnsigned
      ? predicate is IrCmpPred.Ugt or IrCmpPred.Uge
      : predicate is IrCmpPred.Sgt or IrCmpPred.Sge;
    if (!descend && !ascend)
      return false;
    if (!ProvesSwap(inner, a.BasePtr, element, left, right, work))
      return false;
    work.UnionWith([condition, left, right, a, b]);
    sort = new(a.BasePtr, element, count, descend);
    return true;
  }

  // The comparison has read both original words. Track those two symbolic values
  // through repeated reads and the two writes in the swap arm, in execution order.
  private static bool ProvesSwap(Inner inner, IrValue storage, IrType element,
      IrLoad left, IrLoad right, HashSet<IrInstruction> work) {
    var values = new Dictionary<IrValue, int>(ReferenceEqualityComparer.Instance) {
      [left] = 0, [right] = 1,
    };
    int[] contents = [0, 1];
    var written = new HashSet<int>();
    foreach (var instruction in inner.Swap.Instructions) {
      switch (instruction) {
        case IrLoad load:
          if (load.IsDeviceRead || !Equals(load.Type, element)
              || !TryCell(load.Pointer, out var read))
            return false;
          values[load] = contents[read];
          work.Add(load);
          break;
        case IrStore store:
          if (store.IsPackedMode13Write || !Equals(store.Value.Type, element)
              || !TryCell(store.Pointer, out var cell) || !written.Add(cell)
              || !values.TryGetValue(store.Value, out var value))
            return false;
          contents[cell] = value;
          work.Add(store);
          break;
      }
    }
    // The caller subsequently rejects every instruction not in the proof's work set.
    return written.Count == 2 && contents is [1, 0];

    bool TryCell(IrValue pointer, out int index) {
      index = -1;
      if (pointer is not IrGep gep || !ReferenceEquals(gep.BasePtr, storage))
        return false;
      if (StaticArrayIndex.Matches(gep, inner.Counter, element, inner.LeftDelta, work))
        index = 0;
      else if (StaticArrayIndex.Matches(gep, inner.Counter, element, inner.RightDelta, work))
        index = 1;
      else
        return false;
      work.Add(gep);
      return true;
    }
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
