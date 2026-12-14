using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0012 — recover integral SSA representations for constant resets, bounded counters and
/// additive accumulators. Prove the whole recurrence before changing any use or definition.
/// </summary>
public static class FloatDemotion {
  private const long _COUNTER_LIMIT = short.MaxValue;
  private const long _EXACT_LIMIT = 1L << 24;

  /// <summary>Returns the number of floating phis replaced by signed integer phis.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm || IrDominators.Build(fn) is not { } dominators)
      return 0;

    var phis = dominators.ReversePostorder.SelectMany(b => b.Phis).Where(p => IsSupported(p.Type)).ToArray();
    if (phis.Length == 0)
      return 0;

    var ranges = new Dictionary<IrValue, ValueRange>();
    foreach (var phi in phis)
      if (ResetRange(phi) is { } reset)
        ranges.Add(phi, reset);

    var counters = new HashSet<IrPhi>();
    foreach (var loop in IrLoopAnalysis.Build(fn, dominators).Loops) {
      if (MatchCounter(loop, dominators) is not { } count)
        continue;
      ranges[count.Phi] = count.Range;
      ranges[count.Update] = count.Range;
      counters.Add(count.Phi);
      foreach (var phi in loop.Header.Phis.Where(p => IsSupported(p.Type) && !ranges.ContainsKey(p)))
        if (AccumulatorRange(phi, count, dominators, ranges) is { } accumulator) {
          ranges.Add(phi, accumulator.Range);
          ranges[accumulator.Update] = accumulator.Range;
          ranges[phi.IncomingFrom(count.Latch)!] = accumulator.Range;
        }
    }

    var selected = phis.Where(p => ranges.ContainsKey(p) && (!counters.Contains(p)
      || p.Users.All(u => IsCounterUse(u, p, ranges)))).ToArray();
    if (selected.Length != 0)
      Rewrite(dominators, selected, ranges);
    return selected.Length;
  }

  private sealed record Counter(IrPhi Phi, IrBinary Update, IrBasicBlock Entry, IrBasicBlock Latch,
    IrBasicBlock Body, long Trips, ValueRange Range);

  private static bool IsSupported(IrType type) => type.IsIeeeFloat && type.Bits is 32 or 64 or 80;

  private static bool IsExact(ValueRange range)
    => !range.IsEmpty && range.Lo >= -_EXACT_LIMIT && range.Hi <= _EXACT_LIMIT;

  private static bool Fits(ValueRange range, IrType type) {
    var whole = ValueRange.OfType(type);
    return !whole.IsTop && !range.IsEmpty && range.Lo >= whole.Lo && range.Hi <= whole.Hi;
  }

  // ConstantInt.Value is a bit pattern; the cast opcode, not the source's declared signedness,
  // determines whether (for example) i16 65535 is -1 or 65535.
  private static long? IntegerConstant(IrConstantInt value, bool signed) {
    if (value.Type.Bits is < 2 or > 32)
      return null;
    var bits = value.Type.Bits;
    var pattern = (long)value.ZeroExtended;
    return signed ? pattern << (64 - bits) >> (64 - bits) : pattern;
  }

  private static long? Integral(IrValue? value) {
    switch (value) {
      case IrConstantFloat c when IsSupported(c.Type) && c.TryGetDoubleExact(out var number):
        return number is >= -_EXACT_LIMIT and <= _EXACT_LIMIT && number == Math.Truncate(number)
          && BitConverter.DoubleToInt64Bits(number) != long.MinValue ? (long)number : null;
      case IrConstantInt i:
        return IntegerConstant(i, i.Type.Signed);
      case IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP, Value: IrConstantInt i } cast
          when IsSupported(cast.Type):
        return IntegerConstant(i, cast.Op == IrCastOp.SIToFP) is { } n
          && n is >= -_EXACT_LIMIT and <= _EXACT_LIMIT ? n : null;
      case IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } cast
          when IsSupported(cast.Type) && IsSupported(cast.Value.Type):
        return Integral(cast.Value);
      default:
        return null;
    }
  }

  private static ValueRange? ResetRange(IrPhi phi) {
    var range = ValueRange.Bottom;
    foreach (var value in phi.Operands) {
      if (Integral(value) is not { } n)
        return null;
      range = range.Join(ValueRange.Of(n));
    }
    return IsExact(range) ? range : null;
  }

  private static Counter? MatchCounter(IrLoopAnalysis.Loop loop, IrDominators dominators) {
    var header = loop.Header;
    if (loop.Latches.Count != 1 || loop.UniqueEnteringBlock is not { } entry
        || header.Predecessors.Count() != 2 || !loop.Blocks.All(b => dominators.Dominates(header, b))
        || header.Terminator is not IrCondBr { Condition: IrCmp guard } branch
        || !loop.Contains(branch.IfTrue) || loop.Contains(branch.IfFalse))
      return null;

    var latch = loop.Latches[0];
    if (!dominators.EdgeDominates(header, branch.IfTrue, latch)
        || guard.Lhs is not IrPhi phi || !ReferenceEquals(phi.Parent, header)
        || !(IsSupported(phi.Type) || phi.Type.IsInteger && phi.Type.Signed && phi.Type.Bits is 16 or 32)
        || phi.IncomingFrom(latch) is not IrBinary update || !ReferenceEquals(update.Lhs, phi)
        || update.Parent is not { } updateBlock || !loop.Contains(updateBlock)
        || !dominators.EdgeDominates(header, branch.IfTrue, updateBlock)
        || Integral(phi.IncomingFrom(entry)) is not { } start
        || Integral(update.Rhs) is not { } step || Integral(guard.Rhs) is not { } limit
        || start is < -_COUNTER_LIMIT or > _COUNTER_LIMIT
        || step is < -_COUNTER_LIMIT or > _COUNTER_LIMIT
        || limit is < -_COUNTER_LIMIT or > _COUNTER_LIMIT)
      return null;

    if (update.Op is IrBinaryOp.Sub or IrBinaryOp.FSub)
      step = -step;
    else if (update.Op is not (IrBinaryOp.Add or IrBinaryOp.FAdd))
      return null;

    var ascending = guard.Pred is IrCmpPred.Folt or IrCmpPred.Fole or IrCmpPred.Slt or IrCmpPred.Sle;
    var descending = guard.Pred is IrCmpPred.Fogt or IrCmpPred.Foge or IrCmpPred.Sgt or IrCmpPred.Sge;
    if (!(ascending && step > 0 || descending && step < 0))
      return null;

    var inclusive = guard.Pred is IrCmpPred.Fole or IrCmpPred.Foge or IrCmpPred.Sle or IrCmpPred.Sge;
    var distance = ascending ? limit - start : start - limit;
    var stride = Math.Abs(step);
    var trips = distance < 0 ? 0 : inclusive ? distance / stride + 1 : (distance + stride - 1) / stride;
    var range = ValueRange.Of(start).Join(ValueRange.Of(start + trips * step));
    if (!IsExact(range) || phi.Type.IsInteger && !Fits(range, phi.Type))
      return null;

    return new(phi, update, entry, latch, branch.IfTrue, trips, range);
  }

  private static (IrBinary Update, ValueRange Range)? AccumulatorRange(IrPhi phi, Counter count,
      IrDominators dominators, Dictionary<IrValue, ValueRange> ranges) {
    if (Integral(phi.IncomingFrom(count.Entry)) is not { } start
        || UnwrapPrecision(phi.IncomingFrom(count.Latch)) is not IrBinary {
          Op: IrBinaryOp.FAdd or IrBinaryOp.FSub } update
        || !ReferenceEquals(UnwrapPrecision(update.Lhs), phi) || update.Parent is not { } block
        || !dominators.EdgeDominates(count.Phi.Parent!, count.Body, block)
        || RangeOf(update.Rhs, ranges) is not { } delta)
      return null;

    if (update.Op == IrBinaryOp.FSub)
      delta = delta.Negate();
    // At most N back edges can carry a new partial sum, regardless of earlier exits.
    var range = ValueRange.Of(start).Add(delta.Multiply(ValueRange.Of(count.Trips)).Join(ValueRange.Of(0)));
    return IsExact(range) ? (update, range) : null;
  }

  // PB evaluates ordinary expressions at x87 precision, then narrows at the assignment.
  // Crossing these casts is exact under the shared ±2^24 proof.
  private static IrValue? UnwrapPrecision(IrValue? value) {
    while (value is IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } cast
        && IsSupported(cast.Type) && IsSupported(cast.Value.Type))
      value = cast.Value;
    return value;
  }

  private static ValueRange? RangeOf(IrValue value, Dictionary<IrValue, ValueRange> ranges) {
    if (ranges.TryGetValue(value, out var known))
      return known;
    if (Integral(value) is { } n)
      return ValueRange.Of(n);
    if (value is IrCast cast && IsSupported(cast.Type)) {
      if (cast.Op is IrCastOp.FPExt or IrCastOp.FPTrunc && IsSupported(cast.Value.Type))
        return RangeOf(cast.Value, ranges);
      if (cast.Op is IrCastOp.SIToFP or IrCastOp.UIToFP && cast.Value.Type.IsInteger
          && cast.Value.Type.Bits is >= 2 and <= 32) {
        var signed = cast.Op == IrCastOp.SIToFP;
        var range = signed == cast.Value.Type.Signed && ranges.TryGetValue(cast.Value, out known)
          ? known : ValueRange.OfType(cast.Value.Type.WithSign(signed));
        return IsExact(range) ? range : null;
      }
    }
    return null;
  }

  private static bool IsCounterUse(IrInstruction user, IrValue phi, Dictionary<IrValue, ValueRange> ranges)
    => user switch {
      IrCast { Op: IrCastOp.FPToSI or IrCastOp.FPToSIRound } => true,
      IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } cast
        => IsSupported(cast.Type) && cast.Users.All(u => IsCounterUse(u, cast, ranges)),
      IrFNeg neg => neg.Users.All(u => u is IrCast { Op: IrCastOp.FPToSI or IrCastOp.FPToSIRound }),
      IrBinary { Op: IrBinaryOp.FAdd or IrBinaryOp.FSub or IrBinaryOp.FMul } b
        => RangeOf(ReferenceEquals(b.Lhs, phi) ? b.Rhs : b.Lhs, ranges) is not null,
      IrCmp c => RangeOf(ReferenceEquals(c.Lhs, phi) ? c.Rhs : c.Lhs, ranges) is not null,
      _ => false,
    };

  private static ValueRange? ArithmeticRange(IrBinary b, Dictionary<IrValue, ValueRange> ranges) {
    if (ranges.TryGetValue(b, out var known))
      return known;
    if (RangeOf(b.Lhs, ranges) is not { } lhs || RangeOf(b.Rhs, ranges) is not { } rhs)
      return null;
    // A negative factor times zero may produce -0, which an integer bridge cannot reproduce.
    var range = b.Op switch {
      IrBinaryOp.FAdd => lhs.Add(rhs),
      IrBinaryOp.FSub => lhs.Subtract(rhs),
      IrBinaryOp.FMul when !(lhs.Contains(0) && rhs.Lo < 0 || rhs.Contains(0) && lhs.Lo < 0)
        => lhs.Multiply(rhs),
      _ => ValueRange.Top,
    };
    return IsExact(range) ? range : null;
  }

  private static void Rewrite(IrDominators dominators, IrPhi[] phis, Dictionary<IrValue, ValueRange> ranges) {
    var replacements = new Dictionary<IrValue, IrValue>();
    foreach (var phi in phis)
      replacements.Add(phi, phi.Parent!.AppendPhi(new IrPhi(IrType.I32) { Name = phi.Name }));

    var updates = phis.SelectMany(p => p.Operands).Select(UnwrapPrecision).OfType<IrBinary>().ToHashSet();
    foreach (var block in dominators.ReversePostorder)
      foreach (var instruction in block.Instructions.ToArray())
        RewriteInstruction(instruction, updates, ranges, replacements);

    foreach (var phi in phis) {
      var replacement = (IrPhi)replacements[phi];
      foreach (var predecessor in phi.IncomingBlocks)
        replacement.AddIncoming(IntegerFor(phi.IncomingFrom(predecessor)!, predecessor.Terminator!, replacements),
          predecessor);
    }

    // Only the remaining float consumers receive a bridge. Keep the original operation's type
    // and hence the ABI, PRINT formatting, and any out-of-range conversion behavior.
    foreach (var (value, integer) in replacements) {
      var original = (IrInstruction)value;
      if (original.Users.Any(u => !replacements.ContainsKey(u))) {
        var block = original.Parent!;
        var anchor = original is IrPhi ? block.Instructions.First(i => i is not IrPhi) : original;
        var bridge = block.InsertBefore(new IrCast(IrCastOp.SIToFP, integer, original.Type), anchor);
        original.ReplaceAllUsesWith(bridge);
      }
    }

    foreach (var value in replacements.Keys)
      ((IrInstruction)value).EraseFromParent();
  }

  private static void RewriteInstruction(IrInstruction instruction, HashSet<IrBinary> updates,
      Dictionary<IrValue, ValueRange> ranges, Dictionary<IrValue, IrValue> replacements) {
    var block = instruction.Parent!;
    switch (instruction) {
      case IrBinary b when IsSupported(b.Type) && (updates.Contains(b)
          || replacements.ContainsKey(b.Lhs) || replacements.ContainsKey(b.Rhs))
          && b.Op is IrBinaryOp.FAdd or IrBinaryOp.FSub or IrBinaryOp.FMul
          && ArithmeticRange(b, ranges) is { } range:
        var op = b.Op switch {
          IrBinaryOp.FAdd => IrBinaryOp.Add,
          IrBinaryOp.FSub => IrBinaryOp.Sub,
          _ => IrBinaryOp.Mul,
        };
        replacements.Add(b, block.InsertBefore(new IrBinary(op, IntegerFor(b.Lhs, b, replacements),
          IntegerFor(b.Rhs, b, replacements)), b));
        ranges[b] = range;
        break;
      case IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } cast when IsSupported(cast.Type)
          && replacements.TryGetValue(cast.Value, out var integer):
        replacements.Add(cast, integer);
        ranges[cast] = ranges[cast.Value];
        break;
      case IrFNeg neg when replacements.TryGetValue(neg.Value, out var operand)
          && ranges[neg.Value].Negate() is { } negative && IsExact(negative)
          && (!negative.Contains(0) || neg.Users.All(u => u is IrCast c && CanConvert(c, negative))):
        replacements.Add(neg, block.InsertBefore(new IrBinary(IrBinaryOp.Sub,
          new IrConstantInt(IrType.I32, 0), operand), neg));
        ranges[neg] = negative;
        break;
      case IrCast cast when replacements.TryGetValue(cast.Value, out var converted)
          && CanConvert(cast, ranges[cast.Value]):
        var result = cast.Type == IrType.I32 ? converted
          : block.InsertBefore(new IrCast(IrCastOp.Trunc, converted, cast.Type), cast);
        cast.ReplaceAllUsesWith(result);
        cast.EraseFromParent();
        break;
      case IrCmp cmp when (replacements.ContainsKey(cmp.Lhs) || replacements.ContainsKey(cmp.Rhs))
          && RangeOf(cmp.Lhs, ranges) is { } && RangeOf(cmp.Rhs, ranges) is { }
          && IntegerPredicate(cmp.Pred) is { } pred:
        var comparison = block.InsertBefore(new IrCmp(pred, IntegerFor(cmp.Lhs, cmp, replacements),
          IntegerFor(cmp.Rhs, cmp, replacements)) { IsSourceCondition = cmp.IsSourceCondition }, cmp);
        cmp.ReplaceAllUsesWith(comparison);
        cmp.EraseFromParent();
        break;
    }
  }

  private static bool CanConvert(IrCast cast, ValueRange range)
    => cast.Op is IrCastOp.FPToSI or IrCastOp.FPToSIRound && cast.Type.IsInteger
       && cast.Type.Signed && cast.Type.Bits is 8 or 16 or 32 && Fits(range, cast.Type);

  private static IrValue IntegerFor(IrValue value, IrInstruction at, Dictionary<IrValue, IrValue> replacements) {
    if (replacements.TryGetValue(value, out var integer))
      return integer;
    if (Integral(value) is { } constant)
      return new IrConstantInt(IrType.I32, constant);
    if (value is IrCast { Op: IrCastOp.FPExt or IrCastOp.FPTrunc } precision)
      return IntegerFor(precision.Value, at, replacements);
    if (value is IrCast { Op: IrCastOp.SIToFP or IrCastOp.UIToFP } cast) {
      if (cast.Value.Type == IrType.I32)
        return cast.Value;
      var op = cast.Value.Type.Bits == 32 ? IrCastOp.BitCast
        : cast.Op == IrCastOp.SIToFP ? IrCastOp.SExt : IrCastOp.ZExt;
      return at.Parent!.InsertBefore(new IrCast(op, cast.Value, IrType.I32), at);
    }

    // A proven integral float can still have an independent, undemoted representation.
    return at.Parent!.InsertBefore(new IrCast(IrCastOp.FPToSI, value, IrType.I32), at);
  }

  private static IrCmpPred? IntegerPredicate(IrCmpPred pred) => pred switch {
    IrCmpPred.Folt => IrCmpPred.Slt,
    IrCmpPred.Fole => IrCmpPred.Sle,
    IrCmpPred.Fogt => IrCmpPred.Sgt,
    IrCmpPred.Foge => IrCmpPred.Sge,
    IrCmpPred.Foeq => IrCmpPred.Eq,
    IrCmpPred.Fone => IrCmpPred.Ne,
    _ => null,
  };
}
