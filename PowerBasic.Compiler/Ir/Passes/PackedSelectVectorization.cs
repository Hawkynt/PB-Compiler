using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0256: replace a lane-wise conditional word store by a compare-mask/select kernel.</summary>
internal static class PackedSelectVectorization {

  private sealed record Selection(IrValue Condition, IrValue True, IrValue False, IrStore TrueStore, IrStore FalseStore);
  private sealed record Range(IrValue Root, long Offset);

  internal static bool TryRewrite(IrModule module, IrFunction function, IrBasicBlock header, int lanes) {
    // Match the same ascending, non-wrapping word counter as the arithmetic vectorizer.
    if (header.Instructions is not [IrPhi counter, IrCmp test, IrCondBr branch]
        || counter.Type != IrType.I16 || !ReferenceEquals(test.Lhs, counter)
        || test.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt)
        || test.Rhs is not IrConstantInt { Value: var limit }
        || limit is < short.MinValue or > short.MaxValue
        || test.Pred == IrCmpPred.Sle && limit == short.MaxValue
        || !ReferenceEquals(test, branch.Condition)
        || CountedLoop.Match(function, header) is not { } loop
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1
        || start.Value is < short.MinValue or > short.MaxValue
        || loop.Trips < Math.Max(8, Math.Min(lanes, 8)) || loop.Trips > short.MaxValue
        || start.Value + loop.Trips > short.MaxValue
        || loop.Preheader.Terminator is not IrBr jump
        || loop.Exit.Predecessors.Count() != 1 || !loop.RunsItsFullCount(function)
        || function.AddressTakenBlocks().Any(loop.Region.Contains)
        || MatchSelection(loop, branch.IfTrue) is not { } selection
        || !TryPlan(function, loop, selection, out var kind, out var ranges))
      return false;

    var kernel = module.FindFunction(kind.Label) ?? module.AddFunction(new IrFunction(kind.Label, IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "c"), new IrArgument(IrType.Ptr, 1, "left"),
       new IrArgument(IrType.Ptr, 2, "right"), new IrArgument(IrType.Ptr, 3, "yes"),
       new IrArgument(IrType.Ptr, 4, "no"), new IrArgument(IrType.I16, 5, "n")]));
    var addresses = new Dictionary<Range, IrValue>();
    IrValue Address(Range range) {
      if (!addresses.TryGetValue(range, out var address))
        addresses[range] = address = loop.Preheader.InsertBefore(
          new IrGep(range.Root, new IrConstantInt(IrType.I32, range.Offset)), jump);
      return address;
    }
    loop.Preheader.InsertBefore(new IrCall(IrType.Void, kernel,
      [.. ranges.Select(Address), new IrConstantInt(IrType.I16, loop.Trips)]), jump);
    var finalCounter = new IrConstantInt(counter.Type, start.Value + loop.Trips);
    foreach (var phi in loop.Exit.Phis.ToList())
      if (phi.IncomingFrom(header) is { } incoming) {
        phi.RemoveIncoming(header);
        phi.AddIncoming(ReferenceEquals(incoming, counter) ? finalCounter : incoming, loop.Preheader);
      }
    foreach (var user in counter.Users.ToList())
      if (user.Parent is { } parent && !loop.Region.Contains(parent))
        for (var i = 0; i < user.Operands.Count; ++i)
          if (ReferenceEquals(user.Operands[i], counter))
            user.SetOperand(i, finalCounter);
    jump.Target = loop.Exit;
    SimplifyCfg.Run(function);
    return true;
  }

  private static Selection? MatchSelection(CountedLoop loop, IrBasicBlock body) {
    if (body.Predecessors.Count() != 1)
      return null;
    if (loop.Region.Count == 2 && ReferenceEquals(body, loop.Latch)
        && body.Instructions.OfType<IrStore>().ToList() is [{ Value: IrSelect select } store])
      return new(select.Condition, select.IfTrue, select.IfFalse, store, store);

    // A source IF/ELSE either stores in each arm or joins two values at a phi before storing.
    if (loop.Region.Count != 5 || body.Terminator is not IrCondBr branch
        || ReferenceEquals(branch.IfTrue, branch.IfFalse)
        || branch.IfTrue.Predecessors.Count() != 1 || branch.IfFalse.Predecessors.Count() != 1
        || branch.IfTrue.Terminator is not IrBr t || branch.IfFalse.Terminator is not IrBr f
        || !ReferenceEquals(t.Target, loop.Latch) || !ReferenceEquals(f.Target, loop.Latch)
        || loop.Latch.Predecessors.Count() != 2)
      return null;
    var stores = loop.Region.SelectMany(b => b.Instructions).OfType<IrStore>().ToList();
    if (stores.Count == 2
        && branch.IfTrue.Instructions.OfType<IrStore>().ToList() is [var yes]
        && branch.IfFalse.Instructions.OfType<IrStore>().ToList() is [var no])
      return new(branch.Condition, yes.Value, no.Value, yes, no);
    if (stores is [{ Value: IrPhi phi } joined] && ReferenceEquals(joined.Parent, loop.Latch)
        && ReferenceEquals(phi.Parent, loop.Latch)
        && phi.IncomingFrom(branch.IfTrue) is { } trueValue && phi.IncomingFrom(branch.IfFalse) is { } falseValue)
      return new(branch.Condition, trueValue, falseValue, joined, joined);
    return null;
  }

  private static bool TryPlan(IrFunction function, CountedLoop loop, Selection selection,
      out PackedSelectKind kind, out Range[] ranges) {
    kind = default;
    ranges = [];
    if (!TryCompare(selection.Condition, out var predicate, out var lhs, out var rhs))
      return false;
    var yes = selection.True;
    var no = selection.False;
    if (IsZero(lhs)) {
      (lhs, rhs) = (rhs, lhs);
      predicate = PackedSelectKind.Swap(predicate);
    }
    if (IsZero(yes)) {
      (yes, no) = (no, yes);
      predicate = PackedSelectKind.Invert(predicate);
    }
    if (lhs is not IrLoad left || yes is not IrLoad trueLoad
        || rhs is not IrLoad && !IsZero(rhs) || no is not IrLoad && !IsZero(no)
        || !selection.True.Type.SameStorage(IrType.I16) || !selection.False.Type.SameStorage(IrType.I16))
      return false;

    var loads = new[] { left, rhs as IrLoad, trueLoad, no as IrLoad };
    if (loads.Any(load => load is not null && (!load.Type.SameStorage(IrType.I16) || load.IsDeviceRead
        || load.Parent is not { } parent || !loop.Region.Contains(parent))))
      return false;
    if (!IsPureRegion(loop, selection, loads))
      return false;

    Range? Access(IrInstruction instruction, IrValue pointer, IrType type, bool writes)
      => IrLoopDependenceAnalysis.ContiguousWordRange(function, loop, new(instruction, pointer, type, writes))
        is { } range ? new(range.Root, range.Offset) : null;
    Range? Read(IrLoad load) => Access(load, load.Pointer, load.Type, false);
    Range? Write(IrStore store) => Access(store, store.Pointer, store.Value.Type, true);
    if (Write(selection.TrueStore) is not { } destination || Write(selection.FalseStore) != destination
        || Read(left) is not { } a || Read(trueLoad) is not { } t)
      return false;
    var b = rhs is IrLoad right ? Read(right) : a; // ignored address for a zero operand
    var f = no is IrLoad falseLoad ? Read(falseLoad) : t;
    if (b is null || f is null)
      return false;
    Range[] sources = [a, b, t, f];
    var bytes = loop.Trips * 2;
    if (sources.Any(source => ReferenceEquals(source.Root, destination.Root)
        && source.Offset != destination.Offset && Math.Abs(source.Offset - destination.Offset) < bytes))
      return false;
    kind = new(predicate, IsZero(rhs), IsZero(no));
    ranges = [destination, .. sources];
    return true;
  }

  private static bool IsPureRegion(CountedLoop loop, Selection selection, IrLoad?[] loads) {
    foreach (var instruction in loop.Region.SelectMany(block => block.Instructions)) {
      if (instruction != loop.Counter && instruction.Users.Any(user =>
          user.Parent is not { } parent || !loop.Region.Contains(parent)))
        return false;
      switch (instruction) {
        case IrLoad load when loads.Contains(load):
        case IrStore store when store == selection.TrueStore || store == selection.FalseStore:
        case IrPhi phi when phi == loop.Counter || phi == selection.TrueStore.Value:
        case IrBr or IrCondBr or IrGep or IrSelect:
        case IrCmp cmp when cmp.Lhs.Type.IsInteger && cmp.Rhs.Type.IsInteger:
        case IrCast cast when cast.Op is IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc:
        case IrBinary binary when binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl:
          break;
        default:
          return false;
      }
    }
    return true;
  }

  private static bool IsZero(IrValue value) => value is IrConstantInt { IsZero: true };

  private static bool TryCompare(IrValue condition, out IrCmpPred predicate, out IrValue lhs, out IrValue rhs) {
    predicate = default;
    lhs = rhs = condition;
    var invert = false;
    // BASIC truth values can carry an extra compare-to-zero around a widened i1.
    if (condition is IrCmp { Pred: IrCmpPred.Eq or IrCmpPred.Ne, Rhs: IrConstantInt { IsZero: true } } truth) {
      var inner = truth.Lhs is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } cast ? cast.Value : truth.Lhs;
      if (inner is IrCmp) {
        condition = inner;
        invert = truth.Pred == IrCmpPred.Eq;
      }
    }
    if (condition is not IrCmp cmp || !PackedSelectKind.Supports(cmp.Pred))
      return false;
    predicate = invert ? PackedSelectKind.Invert(cmp.Pred) : cmp.Pred;
    lhs = NarrowWord(cmp.Lhs);
    rhs = NarrowWord(cmp.Rhs);
    return (lhs.Type.SameStorage(IrType.I16) || IsZero(lhs))
        && (rhs.Type.SameStorage(IrType.I16) || IsZero(rhs));
  }

  private static IrValue NarrowWord(IrValue value)
    => value is IrCast { Op: IrCastOp.SExt, Value: { Type: { IsInteger: true, Bits: 16 } } word } ? word : value;
}
