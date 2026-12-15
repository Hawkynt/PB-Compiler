namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Recognizes exact narrowing and saturated byte arithmetic in counted native loops.</summary>
internal static class SaturatingPack {

  private sealed record Element(IrValue Base, long Offset);

  internal static bool TryRewrite(IrModule module, IrFunction function, IrBasicBlock header, int vectorBytes) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || header.Instructions.Count != 3 || header.Instructions[0] is not IrPhi counter
        || !ReferenceEquals(header.Instructions[1], compare)
        || counter.Type != IrType.I16 || !ReferenceEquals(compare.Lhs, counter)
        || compare.Rhs is not IrConstantInt limit
        || compare.Pred is not (IrCmpPred.Sle or IrCmpPred.Slt)
        || compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return false;
    var predecessors = header.Predecessors.ToArray();
    if (predecessors.Length != 2 || counter.IncomingBlocks.Count != 2)
      return false;
    var exit = branch.IfFalse;
    if (ReferenceEquals(exit, header) || CollectBody(branch.IfTrue, header, exit) is not { } blocks)
      return false;
    if (predecessors.Where(block => blocks.Contains(block)).ToArray() is not [var latch]
        || latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header))
      return false;
    var preheader = predecessors.Single(block => !ReferenceEquals(block, latch));
    if (preheader.Terminator is not IrBr jump
        || counter.IncomingFrom(preheader) is not IrConstantInt initial
        || counter.IncomingFrom(latch) is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(next.Parent, latch))
      return false;
    var start = unchecked((short)initial.ZeroExtended);
    var last = (long)unchecked((short)limit.ZeroExtended) - (compare.Pred == IrCmpPred.Slt ? 1 : 0);
    var trip = last - start + 1;
    if (last >= short.MaxValue || trip < Math.Max(8, Math.Min(vectorBytes, 16)) || trip > short.MaxValue
        || !IsClosed(function, header, branch.IfTrue, blocks))
      return false;

    var instructions = blocks.SelectMany(block => block.Instructions).ToArray();
    if (instructions.OfType<IrLoad>().ToArray() is not [IrLoad { IsDeviceRead: false } load]
        || load.Type != IrType.I16 && load.Type != IrType.I8 && load.Type != IrType.U8
        || instructions.OfType<IrStore>().ToArray() is not [IrStore { IsPackedMode13Write: false,
          IsPackedPrivateWrite: false } store]
        || !ReferenceEquals(store.Parent, latch) || store.Value.Type is not { IsInteger: true, Bits: 8 }
        || store.Value is not IrCast { Op: IrCastOp.Trunc } narrow
        || narrow.Value.Type is not { IsInteger: true, Bits: >= 16 }
        || instructions.Any(instruction => !IsPureBodyInstruction(instruction, store, load)
          || instruction.Users.Any(user => !blocks.Contains(user.Parent!) && !ReferenceEquals(user, counter))))
      return false;
    if (MatchElement(load.Pointer, counter, start, trip, load.Type.Bits / 8) is not { } source
        || MatchElement(store.Pointer, counter, start, trip, 1) is not { } destination
        || ReferenceEquals(source.Base, destination.Base))
      return false;

    var signed = store.Value.Type.Signed;
    var lower = signed ? -128 : 0;
    var upper = signed ? 127 : 255;
    foreach (var raw in instructions.Prepend(load).Distinct()) {
      if (Addend(raw, load) is not { } addend
          || SelectKernel(load.Type, signed, addend) is not { } kernel
          || !ProvesClamp(branch.IfTrue, latch, header, narrow.Value, raw, instructions, lower, upper, load.Type, addend))
        continue;
      Rewrite(module, function, header, blocks, preheader, jump, exit, counter, last + 1,
        source, destination, trip, kernel.Name, kernel.Bias);
      return true;
    }
    return false;
  }

  private static HashSet<IrBasicBlock>? CollectBody(IrBasicBlock entry, IrBasicBlock header, IrBasicBlock exit) {
    var blocks = new HashSet<IrBasicBlock>();
    var active = new HashSet<IrBasicBlock>();
    bool Visit(IrBasicBlock block) {
      if (ReferenceEquals(block, header))
        return true;
      if (ReferenceEquals(block, exit) || active.Contains(block) || blocks.Count >= 12)
        return false;
      if (!blocks.Add(block))
        return true;
      active.Add(block);
      var ok = block.Terminator is IrBr or IrCondBr && block.Successors.All(Visit);
      active.Remove(block);
      return ok;
    }
    return Visit(entry) && blocks.Count > 0 ? blocks : null;
  }

  private static bool IsClosed(IrFunction function, IrBasicBlock header, IrBasicBlock entry,
      HashSet<IrBasicBlock> blocks) {
    var addressed = function.AddressTakenBlocks();
    return !addressed.Contains(header) && !blocks.Any(addressed.Contains)
      && blocks.All(block => block.Predecessors.All(pred => blocks.Contains(pred)
        || ReferenceEquals(block, entry) && ReferenceEquals(pred, header)));
  }

  private static bool IsPureBodyInstruction(IrInstruction instruction, IrStore store, IrLoad load)
    => ReferenceEquals(instruction, store) || ReferenceEquals(instruction, load)
      || instruction is IrBr or IrCondBr or IrGep
      || instruction is IrPhi phi && !phi.Type.IsFloat
      || instruction is IrCmp cmp && (!cmp.Lhs.Type.IsFloat && !cmp.Rhs.Type.IsFloat
        || IsExactFloatWord(cmp.Lhs) && IsExactFloatWord(cmp.Rhs))
      || instruction is IrSelect select && (!select.Type.IsFloat || IsExactFloatWord(select))
      || instruction is IrCast { Op: IrCastOp.SIToFP } toFloat && IsExactFloatWord(toFloat)
      || instruction is IrCast { Op: IrCastOp.FPToSIRound, Type: var integer } toWord
        && integer == IrType.I16 && IsExactFloatWord(toWord.Value)
      || instruction is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc or IrCastOp.BitCast }
      || instruction is IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
        or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor }
      || instruction is IrBinary { Op: IrBinaryOp.Shl, Rhs: IrConstantInt shift } binary
        && shift.Value >= 0 && shift.Value < binary.Type.Bits;

  // A negative literal in BASIC's MIN%/MAX% can cause an intermediate SINGLE
  // comparison, even though its operands and final result are integers. Binary32
  // represents every signed word exactly. Only admit that closed decision language:
  // no floating arithmetic, NaNs, fractions, out-of-range values or float phis.
  private static bool IsExactFloatWord(IrValue value) => value.Type == IrType.F32 && value switch {
    IrConstantFloat constant => ExactFloatWord(constant) is not null,
    IrCast { Op: IrCastOp.SIToFP, Value.Type: var integer } => integer == IrType.I16,
    IrSelect select => IsExactFloatWord(select.IfTrue) && IsExactFloatWord(select.IfFalse),
    _ => false,
  };

  private static long? ExactFloatWord(IrConstantFloat constant)
    => constant.Type == IrType.F32 && constant.TryGetDoubleExact(out var value)
      && value is >= short.MinValue and <= short.MaxValue && value == Math.Truncate(value)
      ? (long)value : null;

  // A wrapping word addition can be moved before the pack; a widened mathematical sum cannot.
  private static short? Addend(IrValue value, IrLoad load) {
    if (value.Type != IrType.I16)
      return null;
    if (ReferenceEquals(value, load))
      return 0;
    var operand = value is IrCast { Op: IrCastOp.Trunc, Value: IrBinary wide } ? wide : value;
    if (operand is not IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub } arithmetic)
      return null;
    bool IsSource(IrValue candidate) => ReferenceEquals(candidate, load)
      || candidate is IrCast cast && ReferenceEquals(cast.Value, load)
        && cast.Op == (load.Type.Signed ? IrCastOp.SExt : IrCastOp.ZExt)
        && cast.Type.Bits >= 16;
    if (IsSource(arithmetic.Lhs) && arithmetic.Rhs is IrConstantInt right)
      return unchecked((short)(arithmetic.Op == IrBinaryOp.Add ? right.Value : -right.Value));
    if (arithmetic.Op == IrBinaryOp.Add && arithmetic.Lhs is IrConstantInt left && IsSource(arithmetic.Rhs))
      return unchecked((short)left.Value);
    return null;
  }

  // Byte lanes need the matching signedness and a representable bias. A signed
  // subtraction by -128 also represents +128 without overflowing a word.
  private static (string Name, short Bias)? SelectKernel(IrType source, bool signed, short addend) {
    if (source == IrType.I16)
      return (signed ? "rt_packed16_pack_signed" : "rt_packed16_pack_unsigned", addend);
    if (source.Signed != signed)
      return null;
    if (!signed)
      return addend switch {
        >= 0 and <= 255 => ("rt_packed8_addsat_unsigned", addend),
        >= -255 and < 0 => ("rt_packed8_subsat_unsigned", (short)-addend),
        _ => null,
      };
    return addend switch {
      >= 0 and <= 127 or -128 => ("rt_packed8_addsat_signed", addend),
      >= -127 and < 0 or 128 => ("rt_packed8_subsat_signed", (short)-addend),
      _ => null,
    };
  }

  // The accepted decision language contains only the input word, constants, sign extension,
  // comparisons and choices (including SSA phis). Between adjacent comparison thresholds every
  // predicate is constant and the result is either the input or a constant. Checking both ends
  // of each such interval therefore proves the entire signed-word domain, not a random sample.
  private static bool ProvesClamp(IrBasicBlock entry, IrBasicBlock latch, IrBasicBlock header,
      IrValue result, IrValue raw, IrInstruction[] instructions, int lower, int upper,
      IrType sourceType, short addend) {
    // A widened byte plus a representable bias cannot wrap the word. The earlier range
    // passes may already have removed one clamp arm, so only reachable words matter.
    // Exhaustively check the 256 possible input bytes, including both endpoints.
    if (sourceType.Bits == 8) {
      var minimum = (sourceType.Signed ? -128 : 0) + addend;
      var maximum = minimum + 255;
      for (var input = minimum; input <= maximum; ++input)
        if (EvaluateIteration(entry, latch, header, result, raw, input) != Math.Clamp(input, lower, upper))
          return false;
      return true;
    }

    var points = new HashSet<int> { short.MinValue, short.MaxValue, -1, 0, 1 };
    foreach (var threshold in instructions.SelectMany(instruction => instruction.Operands)
        .Select(value => value switch {
          IrConstantInt integer => (long?)SignedConstant(integer),
          IrConstantFloat floating => ExactFloatWord(floating),
          _ => null,
        }).OfType<long>().Concat([(long)lower, upper])) {
      if (threshold is >= short.MinValue and <= short.MaxValue)
        for (var delta = -1; delta <= 1; ++delta)
          if (threshold + delta is >= short.MinValue and <= short.MaxValue)
            points.Add((int)threshold + delta);
    }
    return points.All(input => EvaluateIteration(entry, latch, header, result, raw, input)
      == Math.Clamp(input, lower, upper));
  }

  private static long SignedConstant(IrConstantInt constant) => constant.Type.Bits switch {
    1 => (long)constant.ZeroExtended,
    8 => (sbyte)constant.ZeroExtended,
    16 => (short)constant.ZeroExtended,
    32 => (int)constant.ZeroExtended,
    _ => constant.Value,
  };

  private static long? EvaluateIteration(IrBasicBlock entry, IrBasicBlock latch, IrBasicBlock header,
      IrValue result, IrValue raw, int input) {
    var incoming = new Dictionary<IrBasicBlock, IrBasicBlock>();
    var block = entry;
    var predecessor = header;
    long? Evaluate(IrValue value) {
      if (ReferenceEquals(value, raw))
        return input;
      return value switch {
        IrConstantInt constant when constant.Type.Bits is 1 or 16 or 32 => SignedConstant(constant),
        IrConstantFloat constant => ExactFloatWord(constant),
        IrCast { Op: IrCastOp.SIToFP } cast when IsExactFloatWord(cast) => Evaluate(cast.Value),
        IrCast { Op: IrCastOp.FPToSIRound, Type: var integer } cast
          when integer == IrType.I16 && IsExactFloatWord(cast.Value) => Evaluate(cast.Value),
        IrPhi phi when phi.Parent is { } parent && incoming.TryGetValue(parent, out var from)
          && phi.IncomingFrom(from) is { } selected => Evaluate(selected),
        IrSelect select when Evaluate(select.Condition) is { } condition
          => Evaluate(condition != 0 ? select.IfTrue : select.IfFalse),
        IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt, Value.Type.Bits: 1 } cast
          when Evaluate(cast.Value) is { } bit => cast.Op == IrCastOp.SExt && bit != 0 ? -1 : bit,
        IrCast { Op: IrCastOp.SExt, Value.Type.Bits: 16, Type.Bits: 32 } cast => Evaluate(cast.Value),
        IrCmp cmp when Evaluate(cmp.Lhs) is { } left && Evaluate(cmp.Rhs) is { } right
          => cmp.Lhs.Type.Bits == 1 && cmp.Pred is not (IrCmpPred.Eq or IrCmpPred.Ne)
            ? null : Compare(cmp.Pred, left, right),
        IrBinary { Type.Bits: 1 } binary when Evaluate(binary.Lhs) is { } left && Evaluate(binary.Rhs) is { } right
          => binary.Op switch { IrBinaryOp.And => left & right, IrBinaryOp.Or => left | right,
            IrBinaryOp.Xor => left ^ right, _ => null },
        _ => null,
      };
    }

    while (incoming.TryAdd(block, predecessor)) {
      if (ReferenceEquals(block, latch))
        return Evaluate(result);
      predecessor = block;
      if (block.Terminator is IrBr jump)
        block = jump.Target;
      else if (block.Terminator is IrCondBr branch && Evaluate(branch.Condition) is { } condition)
        block = condition != 0 ? branch.IfTrue : branch.IfFalse;
      else
        return null;
      if (ReferenceEquals(block, header))
        return null;
    }
    return null;
  }

  private static long? Compare(IrCmpPred predicate, long left, long right) => predicate switch {
    IrCmpPred.Eq or IrCmpPred.Foeq => left == right ? 1 : 0,
    IrCmpPred.Ne or IrCmpPred.Fone => left != right ? 1 : 0,
    IrCmpPred.Slt or IrCmpPred.Folt => left < right ? 1 : 0,
    IrCmpPred.Sle or IrCmpPred.Fole => left <= right ? 1 : 0,
    IrCmpPred.Sgt or IrCmpPred.Fogt => left > right ? 1 : 0,
    IrCmpPred.Sge or IrCmpPred.Foge => left >= right ? 1 : 0,
    _ => null,
  };

  // Prove every address in the finite trip, respecting the original fixed-width casts and
  // arithmetic. Different allocated objects and in-bounds, contiguous ranges are mandatory.
  private static Element? MatchElement(IrValue pointer, IrPhi counter, long start, long trip, int stride) {
    if (pointer is not IrGep { ElementType: null } gep || gep.BasePtr.Type.IsFarPointer)
      return null;
    var size = gep.BasePtr switch {
      IrAlloca allocation when allocation.Allocated.IsInteger && allocation.Allocated.Bits == stride * 8
        => (long)allocation.Count * stride,
      IrGlobalVariable global when global.ValueType.IsInteger && global.ValueType.Bits == stride * 8
        && !global.HasConstantInitializer => (long)global.Count * stride,
      _ => 0,
    };
    if (size <= 0 || size > 65536 || OffsetAt(gep.ByteOffset, counter, start) is not { } first
        || first < 0 || first + trip * stride > size)
      return null;
    for (var i = 1L; i < trip; ++i)
      if (OffsetAt(gep.ByteOffset, counter, start + i) != first + i * stride)
        return null;
    return new(gep.BasePtr, first);
  }

  private static long? OffsetAt(IrValue value, IrPhi counter, long at) {
    if (ReferenceEquals(value, counter))
      return at;
    if (!value.Type.IsInteger || value.Type.Bits is < 1 or > 32)
      return null;
    long? result = value switch {
      IrConstantInt constant => (long?)constant.ZeroExtended,
      IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc or IrCastOp.BitCast } cast
        when OffsetAt(cast.Value, counter, at) is { } operand
        => cast.Op == IrCastOp.SExt ? SignExtend(operand, cast.Value.Type.Bits)
          : operand & ((1L << cast.Value.Type.Bits) - 1),
      IrBinary binary when OffsetAt(binary.Lhs, counter, at) is { } left
        && OffsetAt(binary.Rhs, counter, at) is { } right => binary.Op switch {
          IrBinaryOp.Add => left + right, IrBinaryOp.Sub => left - right,
          IrBinaryOp.Mul => unchecked(left * right),
          IrBinaryOp.Shl when right >= 0 && right < binary.Type.Bits => left << (int)right,
          _ => null,
        },
      _ => null,
    };
    if (result is not { } bits)
      return null;
    return value.Type.Signed ? SignExtend(bits, value.Type.Bits) : bits & ((1L << value.Type.Bits) - 1);
  }

  private static long SignExtend(long bits, int width) => (bits << (64 - width)) >> (64 - width);

  private static void Rewrite(IrModule module, IrFunction function, IrBasicBlock header,
      HashSet<IrBasicBlock> blocks, IrBasicBlock preheader, IrBr jump, IrBasicBlock exit, IrPhi counter,
      long exitValue, Element source, Element destination, long trip, string name, short addend) {
    var kernel = module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "dst"), new IrArgument(IrType.Ptr, 1, "src"),
       new IrArgument(IrType.I16, 2, "addend"), new IrArgument(IrType.I16, 3, "n")]));
    IrValue Start(Element element) => preheader.InsertBefore(
      new IrGep(element.Base, new IrConstantInt(IrType.I32, element.Offset)), jump);
    preheader.InsertBefore(new IrCall(IrType.Void, kernel, [Start(destination), Start(source),
      new IrConstantInt(IrType.I16, addend), new IrConstantInt(IrType.I16, trip)]), jump);

    var final = new IrConstantInt(counter.Type, exitValue);
    foreach (var phi in exit.Phis.ToArray())
      if (phi.IncomingFrom(header) is { } incoming) {
        phi.RemoveIncoming(header);
        phi.AddIncoming(ReferenceEquals(incoming, counter) ? final : incoming, preheader);
      }
    foreach (var user in counter.Users.ToArray())
      if (!ReferenceEquals(user.Parent, header) && !blocks.Contains(user.Parent!))
        for (var i = 0; i < user.Operands.Count; ++i)
          if (ReferenceEquals(user.Operands[i], counter))
            user.SetOperand(i, final);
    jump.Target = exit;
    foreach (var block in blocks)
      function.RemoveBlock(block);
    function.RemoveBlock(header);
  }
}
