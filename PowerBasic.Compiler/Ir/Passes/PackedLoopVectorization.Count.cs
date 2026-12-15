namespace PowerBasic.Compiler.Ir.Passes;

public static partial class PackedLoopVectorization {

  private sealed record CountLoop(IrBasicBlock Preheader, IrBasicBlock Header, IrBasicBlock Exit,
    IrBasicBlock[] Bodies, IrPhi Counter, IrPhi Accumulator, IrValue Initial, Element A, long Key,
    long Trip, long ExitValue);

  private sealed record CountShape(IrBasicBlock Latch, IrBasicBlock[] Bodies, IrCmp Condition, IrValue Update);

  /// <summary>A loop-carried word count incremented exactly once for each matching lane.</summary>
  private static CountLoop? MatchCount(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp bound } branch
        || header.Phis.ToList() is not [var first, var second] || header.Instructions.Count != 4
        || !ReferenceEquals(header.Instructions[2], bound)
        || bound.Lhs is not IrPhi counter || counter.Type != IrType.I16
        || bound.Rhs is not IrConstantInt { Value: var limit }
        || bound.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt)
        || !ReferenceEquals(counter, first) && !ReferenceEquals(counter, second))
      return null;
    var accumulator = ReferenceEquals(counter, first) ? second : first;
    if (accumulator.Type != IrType.I16 || MatchCountBody(branch.IfTrue, header, accumulator) is not { } shape)
      return null;
    IrBasicBlock[] blocks = [header, .. shape.Bodies];
    if (blocks.Distinct().Count() != blocks.Length || blocks.Contains(branch.IfFalse)
        || blocks.Any(function.AddressTakenBlocks().Contains)
        || branch.IfTrue.Predecessors.Count() != 1
        || bound.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;
    var predecessors = header.Predecessors.ToList();
    if (predecessors.Count != 2 || !predecessors.Contains(shape.Latch)
        || counter.IncomingBlocks.Count != 2 || accumulator.IncomingBlocks.Count != 2)
      return null;
    var preheader = predecessors.Single(p => !ReferenceEquals(p, shape.Latch));
    if (blocks.Contains(preheader) || preheader.Terminator is not IrBr
        || counter.IncomingFrom(preheader) is not IrConstantInt { Value: var start }
        || accumulator.IncomingFrom(preheader) is not { } initial
        || counter.IncomingFrom(shape.Latch) is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(next.Parent, shape.Latch))
      return null;

    var last = bound.Pred == IrCmpPred.Sle ? limit : limit - 1;
    var trip = last - start + 1;
    if (start < short.MinValue || last >= short.MaxValue || trip <= 0 || trip > short.MaxValue)
      return null;
    if (shape.Condition.Pred != IrCmpPred.Eq)
      return null;
    var load = shape.Condition.Lhs as IrLoad ?? shape.Condition.Rhs as IrLoad;
    var key = shape.Condition.Lhs as IrConstantInt ?? shape.Condition.Rhs as IrConstantInt;
    if (load is not { IsDeviceRead: false, Type: { IsInteger: true, Bits: 16 } }
        || key is not { Type: { IsInteger: true, Bits: 16 } }
        || ProvenElementAt(load.Pointer, counter, start, trip) is not { } a
        || !IsPureCount(shape, counter, accumulator, load))
      return null;
    return new(preheader, header, branch.IfFalse, shape.Bodies, counter, accumulator, initial, a, key.Value,
      trip, last + 1);
  }

  private static bool IsIncrement(IrValue value, IrPhi accumulator)
    => value is IrBinary { Op: IrBinaryOp.Add } add
       && (ReferenceEquals(add.Lhs, accumulator) && add.Rhs is IrConstantInt { Value: 1 }
           || ReferenceEquals(add.Rhs, accumulator) && add.Lhs is IrConstantInt { Value: 1 });

  private static CountShape? MatchCountBody(IrBasicBlock body, IrBasicBlock header, IrPhi accumulator) {
    if (body.Terminator is IrBr jump && ReferenceEquals(jump.Target, header)) {
      var update = accumulator.IncomingFrom(body);
      if (update is IrSelect select && IsIncrement(select.IfTrue, accumulator)
          && ReferenceEquals(select.IfFalse, accumulator) && SourceComparison(select.Condition) is { } selected)
        return new(body, [body], selected, select);
      if (update is IrBinary binary && ReferenceEquals(binary.Lhs, accumulator)
          && binary.Rhs is IrCast cast && SourceComparison(cast.Value) is { } compared
          && (binary.Op == IrBinaryOp.Add && cast.Op == IrCastOp.ZExt
              || binary.Op == IrBinaryOp.Sub && cast.Op == IrCastOp.SExt))
        return new(body, [body], compared, binary);
      return null;
    }

    if (body.Terminator is not IrCondBr choice || SourceComparison(choice.Condition) is not { } comparison
        || choice.IfTrue.Terminator is not IrBr trueJump || choice.IfTrue.Predecessors.Count() != 1)
      return null;
    var latch = trueJump.Target;
    var falseArm = ReferenceEquals(choice.IfFalse, latch) ? null : choice.IfFalse;
    if (falseArm is not null && (falseArm.Instructions is not [IrBr falseJump]
        || !ReferenceEquals(falseJump.Target, latch) || falseArm.Predecessors.Count() != 1))
      return null;
    if (latch.Predecessors.Count() != 2 || latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header)
        || latch.Phis.ToList() is not [var merge] || !ReferenceEquals(accumulator.IncomingFrom(latch), merge)
        || merge.IncomingFrom(choice.IfTrue) is not { } increment || !IsIncrement(increment, accumulator)
        || !ReferenceEquals(merge.IncomingFrom(falseArm ?? body), accumulator))
      return null;
    return new(latch, falseArm is null ? [body, choice.IfTrue, latch] : [body, choice.IfTrue, falseArm, latch],
      comparison, merge);
  }

  private static bool IsPureCount(CountShape shape, IrPhi counter, IrPhi accumulator, IrLoad load) {
    foreach (var instruction in shape.Bodies.SelectMany(block => block.Instructions)) {
      if (instruction is IrBr or IrCondBr)
        continue;
      if (instruction is IrLoad read && !ReferenceEquals(read, load))
        return false;
      if (instruction is not (IrLoad or IrGep or IrCmp or IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc }
          or IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl })
          && !ReferenceEquals(instruction, shape.Update))
        return false;
      if (instruction.Users.Any(user => !shape.Bodies.Contains(user.Parent!)
          && !ReferenceEquals(user, counter) && !ReferenceEquals(user, accumulator)))
        return false;
    }
    return true;
  }

  private static bool RewriteCount(IrModule module, IrFunction function, CountLoop loop) {
    const string label = "rt_packed16_count_eq";
    var kernel = module.FindFunction(label) ?? module.AddFunction(new IrFunction(label, IrType.I16,
      [new IrArgument(IrType.Ptr, 0, "a"), new IrArgument(IrType.I16, 1, "key"),
       new IrArgument(IrType.I16, 2, "n")]));
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    var address = preheader.InsertBefore(new IrGep(loop.A.Base, new IrConstantInt(IrType.I32, loop.A.Offset)), jump);
    var count = preheader.InsertBefore(new IrCall(IrType.I16, kernel, [address,
      new IrConstantInt(IrType.I16, unchecked((short)loop.Key)), new IrConstantInt(IrType.I16, loop.Trip)]), jump);
    var result = preheader.InsertBefore(new IrBinary(IrBinaryOp.Add, loop.Initial, count), jump);
    var exitCounter = new IrConstantInt(IrType.I16, loop.ExitValue);
    IrValue Translate(IrValue value) => ReferenceEquals(value, loop.Counter) ? exitCounter
      : ReferenceEquals(value, loop.Accumulator) ? result : value;
    foreach (var phi in loop.Exit.Phis.ToList())
      if (phi.IncomingFrom(loop.Header) is { } incoming) {
        phi.RemoveIncoming(loop.Header);
        phi.AddIncoming(Translate(incoming), preheader);
      }
    foreach (var value in new[] { loop.Counter, loop.Accumulator })
      foreach (var user in value.Users.ToList())
        if (!ReferenceEquals(user.Parent, loop.Header) && !loop.Bodies.Contains(user.Parent!))
          for (var i = 0; i < user.Operands.Count; ++i)
            if (ReferenceEquals(user.Operands[i], value))
              user.SetOperand(i, Translate(value));
    ((IrBr)jump).Target = loop.Exit;
    foreach (var body in loop.Bodies)
      function.RemoveBlock(body);
    function.RemoveBlock(loop.Header);
    return true;
  }
}
