namespace PowerBasic.Compiler.Ir.Passes;

public static partial class PackedLoopVectorization {

  private sealed record CountLoop(IrBasicBlock Preheader, IrBasicBlock Header, IrBasicBlock Exit,
    IrBasicBlock[] Bodies, IrPhi Counter, IrPhi Accumulator, IrValue Initial, Element A, long Key,
    long Trip, long ExitValue);

  private sealed record CountPredicate(IrLoad Load, ushort Key);

  // The count update is an affine function of the incoming accumulator, modulo one word.
  private readonly record struct CountDelta(ushort Scale, ushort Offset) {
    public CountDelta Plus(CountDelta other, bool subtract) => new(
      unchecked((ushort)(this.Scale + (subtract ? -other.Scale : other.Scale))),
      unchecked((ushort)(this.Offset + (subtract ? -other.Offset : other.Offset))));
  }

  /// <summary>
  /// A loop-carried word count incremented exactly once for each matching lane. Prove the update
  /// for both outcomes of one equality, independently of whether scalar cleanup left a diamond,
  /// forwarded a phi, or turned the conditional into arithmetic/selects.
  /// </summary>
  private static CountLoop? MatchCount(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp bound }
        || header.Phis.ToList() is not [var first, var second] || header.Instructions.Count != 4
        || !ReferenceEquals(header.Instructions[2], bound)
        || bound.Lhs is not IrPhi counter || counter.Type != IrType.I16
        || bound.Rhs is not IrConstantInt { Value: var limit }
        || bound.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt)
        || !ReferenceEquals(counter, first) && !ReferenceEquals(counter, second))
      return null;
    var accumulator = ReferenceEquals(counter, first) ? second : first;
    if (accumulator.Type != IrType.I16
        || CountedLoop.Match(function, header) is not { } loop
        || !loop.RunsItsFullCount(function)
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1
        || loop.Preheader.Terminator is not IrBr
        || accumulator.IncomingBlocks.Count != 2
        || accumulator.IncomingFrom(loop.Preheader) is not { } initial
        || accumulator.IncomingFrom(loop.Latch) is not { } update
        || loop.Region.Any(function.AddressTakenBlocks().Contains)
        || bound.Users.Any(user => !ReferenceEquals(user, header.Terminator)))
      return null;

    var last = bound.Pred == IrCmpPred.Sle ? limit : limit - 1;
    var trip = loop.Trips;
    if (start.Value < short.MinValue || last >= short.MaxValue || trip <= 0 || trip > short.MaxValue)
      return null;
    var bodies = loop.Region.Where(block => !ReferenceEquals(block, header)).ToArray();
    if (bodies.Any(block => block.Predecessors.Any(pred => !loop.Region.Contains(pred))))
      return null;

    foreach (var comparison in bodies.SelectMany(block => block.Instructions).OfType<IrCmp>()) {
      if (MatchCountPredicate(comparison) is not { } predicate
          || ProvenElementAt(predicate.Load.Pointer, counter, start.Value, trip) is not { } a
          || !IsPureCount(bodies, counter, accumulator, predicate.Load)
          || TraceCount(loop, predicate, true) is not { } equalPath
          || TraceCount(loop, predicate, false) is not { } otherPath
          || bodies.Any(block => !equalPath.ContainsKey(block) && !otherPath.ContainsKey(block))
          || EvaluateCount(update, accumulator, predicate, equalPath, true, 32) != new CountDelta(1, 1)
          || EvaluateCount(update, accumulator, predicate, otherPath, false, 32) != new CountDelta(1, 0))
        continue;
      return new(loop.Preheader, header, loop.Exit, bodies, counter, accumulator, initial, a, predicate.Key,
        trip, last + 1);
    }
    return null;
  }

  /// <summary>Recognize a word equality, including a losslessly widened comparison against a constant.</summary>
  private static CountPredicate? MatchCountPredicate(IrCmp compare) {
    // PB can type a negative literal as floating point, even when the array element is
    // INTEGER. Every signed/unsigned word is exactly representable in binary32 and wider.
    // Accept only an exact, in-range integral key; no rounding, NaNs or fractional keys.
    if (compare.Pred is IrCmpPred.Foeq or IrCmpPred.Fone)
      return MatchPromotedCountPredicate(compare);
    if (compare.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne))
      return null;
    var (value, constant) = compare.Rhs is IrConstantInt right ? (compare.Lhs, right)
      : compare.Lhs is IrConstantInt left ? (compare.Rhs, left) : (null, null);
    if (value is null || constant is null || !value.Type.IsInteger
        || !value.Type.SameStorage(constant.Type) || value.Type.Bits is < 16 or > 64)
      return null;
    var key = unchecked((ushort)constant.ZeroExtended);
    if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } cast) {
      // The complete widened bit pattern, not merely the low word, has to agree.
      var expected = cast.Op == IrCastOp.SExt ? unchecked((ulong)(short)key) : key;
      var mask = value.Type.Bits == 64 ? ulong.MaxValue : (1UL << value.Type.Bits) - 1;
      if ((expected & mask) != constant.ZeroExtended)
        return null;
      value = cast.Value;
    } else if (value.Type.Bits != 16)
      return null;
    return value is IrLoad { IsDeviceRead: false, Type: { IsInteger: true, Bits: 16 } } load
      ? new(load, key) : null;
  }

  private static CountPredicate? MatchPromotedCountPredicate(IrCmp compare) {
    var (value, constant) = compare.Rhs is IrConstantFloat right ? (compare.Lhs, right)
      : compare.Lhs is IrConstantFloat left ? (compare.Rhs, left) : (null, null);
    if (value is not IrCast {
          Op: IrCastOp.SIToFP or IrCastOp.UIToFP,
          Type: { IsIeeeFloat: true, Bits: >= 32 },
          Value: IrLoad { IsDeviceRead: false, Type: { IsInteger: true, Bits: 16 } } load,
        } cast
        || constant is null || !value.Type.SameStorage(constant.Type)
        || !constant.TryGetDoubleExact(out var key) || !double.IsFinite(key)
        || key != Math.Truncate(key))
      return null;
    if (cast.Op == IrCastOp.SIToFP ? key < short.MinValue || key > short.MaxValue
        : key < ushort.MinValue || key > ushort.MaxValue)
      return null;
    return new(load, unchecked((ushort)(int)key));
  }

  /// <summary>Follow one iteration for a fixed equality outcome, recording the phi edges taken.</summary>
  private static Dictionary<IrBasicBlock, IrBasicBlock>? TraceCount(CountedLoop loop,
      CountPredicate predicate, bool equal) {
    var path = new Dictionary<IrBasicBlock, IrBasicBlock>();
    var previous = loop.Header;
    var block = ((IrCondBr)loop.Header.Terminator!).IfTrue;
    while (!ReferenceEquals(block, loop.Header)) {
      if (!loop.Region.Contains(block) || !path.TryAdd(block, previous))
        return null;
      var next = block.Terminator switch {
        IrBr jump => jump.Target,
        IrCondBr choice when CountTruth(choice.Condition, predicate, equal, 16) is { } truth
          => truth ? choice.IfTrue : choice.IfFalse,
        _ => null,
      };
      if (next is null)
        return null;
      previous = block;
      block = next;
    }
    return ReferenceEquals(previous, loop.Latch) ? path : null;
  }

  private static bool? CountTruth(IrValue value, CountPredicate predicate, bool equal, int depth) {
    if (depth <= 0 || !value.Type.IsBool)
      return null;
    if (value is IrConstantInt constant)
      return !constant.IsZero;
    if (value is IrCmp compare) {
      if (MatchCountPredicate(compare) is { } found && found == predicate)
        return (compare.Pred is IrCmpPred.Eq or IrCmpPred.Foeq) == equal;
      if (compare.Pred is IrCmpPred.Eq or IrCmpPred.Ne
          && compare.Rhs is IrConstantInt { IsZero: true }
          && compare.Lhs is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } cast
          && CountTruth(cast.Value, predicate, equal, depth - 1) is { } inner)
        return (compare.Pred == IrCmpPred.Ne) == inner;
    }
    if (value is IrBinary { Op: IrBinaryOp.Xor, Rhs: IrConstantInt { Value: 1 } } xor
        && CountTruth(xor.Lhs, predicate, equal, depth - 1) is { } truth)
      return !truth;
    return null;
  }

  /// <summary>Prove the low word of the back-edge value is accumulator + a fixed delta.</summary>
  private static CountDelta? EvaluateCount(IrValue value, IrPhi accumulator, CountPredicate predicate,
      Dictionary<IrBasicBlock, IrBasicBlock> path, bool equal, int depth) {
    if (depth <= 0 || !value.Type.IsInteger || value.Type.Bits < 16)
      return null;
    if (ReferenceEquals(value, accumulator))
      return new(1, 0);
    if (value is IrConstantInt constant)
      return new(0, unchecked((ushort)constant.ZeroExtended));
    CountDelta? Eval(IrValue operand) => EvaluateCount(operand, accumulator, predicate, path, equal, depth - 1);
    switch (value) {
      case IrPhi phi when phi.Parent is { } block && path.TryGetValue(block, out var predecessor)
          && phi.IncomingFrom(predecessor) is { } incoming:
        return Eval(incoming);
      case IrSelect select when CountTruth(select.Condition, predicate, equal, 16) is { } truth:
        return Eval(truth ? select.IfTrue : select.IfFalse);
      case IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } cast when cast.Value.Type.IsBool
          && CountTruth(cast.Value, predicate, equal, 16) is { } bit:
        return new(0, !bit ? (ushort)0 : cast.Op == IrCastOp.SExt ? ushort.MaxValue : (ushort)1);
      case IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast
          when cast.Value.Type.Bits >= 16:
        return Eval(cast.Value);
      case IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub } binary
          when Eval(binary.Lhs) is { } left && Eval(binary.Rhs) is { } right:
        return left.Plus(right, binary.Op == IrBinaryOp.Sub);
      default:
        return null;
    }
  }

  private static bool IsPureCount(IrBasicBlock[] bodies, IrPhi counter, IrPhi accumulator, IrLoad load) {
    foreach (var instruction in bodies.SelectMany(block => block.Instructions)) {
      if (instruction is IrBr or IrCondBr)
        continue;
      if (instruction is IrLoad read && !ReferenceEquals(read, load))
        return false;
      if (instruction is not (IrLoad or IrGep or IrCmp or IrPhi or IrSelect
          or IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc }
          or IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl or IrBinaryOp.Xor })
          && !(instruction is IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP,
              Type: { IsIeeeFloat: true, Bits: >= 32 } } promotion && ReferenceEquals(promotion.Value, load)))
        return false;
      if (instruction.Users.Any(user => !bodies.Contains(user.Parent!)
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
