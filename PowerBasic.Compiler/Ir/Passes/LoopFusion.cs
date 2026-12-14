using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0062 — fuse adjacent counted loops without changing observable value or memory order.</summary>
public static class LoopFusion {

  private sealed record Candidate(CountedLoop Loop, IrBasicBlock Body, IrBinary Next, IrConstantInt Start,
    IrConstantInt Step);

  private sealed record Schedule(long FirstOffset, long SecondOffset, bool SameProgression, bool EqualTrips);

  /// <summary>Fuses compatible adjacent loops; returns the number of removed loop headers.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm || fn.Entry is null)
      return 0;

    var changed = 0;
    foreach (var header in fn.Blocks.ToList()) {
      if (header.Parent is null)
        continue;
      while (TryMatch(fn, header) is { } first
          && first.Loop.Exit.Instructions is [IrBr toSecond]
          && TryMatch(fn, toSecond.Target) is { } second
          && MatchSchedule(fn, first, second) is { } schedule) {
        if (schedule.EqualTrips)
          ApplyEqual(fn, first, second, schedule.SameProgression);
        else
          ApplyContained(fn, first, second);
        ++changed;
      }
    }
    return changed;
  }

  private static Candidate? TryMatch(IrFunction fn, IrBasicBlock header) {
    if (header.IsSourceEmptyLoopHeader
        || CountedLoop.Match(fn, header) is not { } loop
        || loop.Trips <= 1
        || !loop.TryConstantProgression(out var start, out var step)
        || !loop.Counter.Type.Signed
        || loop.Counter.Type.Bits is not (8 or 16 or 32 or 64)
        || loop.Test.Rhs is not IrConstantInt limit
        || !Equals(limit.Type, loop.Counter.Type)
        || CountedLoop.Truncate(start.Type, start.Value) != start.Value
        || CountedLoop.Truncate(step.Type, step.Value) != step.Value
        || CountedLoop.Truncate(limit.Type, limit.Value) != limit.Value
        || header.Instructions is not [IrPhi, IrCmp, IrCondBr branch]
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary next
        || !ReferenceEquals(next.Parent, loop.Latch)
        || next.Users.Any(user => !ReferenceEquals(user, loop.Counter))
        || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header)
        || loop.Preheader.Terminator is not IrBr entry || !ReferenceEquals(entry.Target, header))
      return null;

    var body = branch.IfTrue;
    if (!ReferenceEquals(body, loop.Latch)
        && (body.Terminator is not IrBr toLatch || !ReferenceEquals(toLatch.Target, loop.Latch)
          || !loop.Latch.Predecessors.SequenceEqual([body])))
      return null;

    if (!body.Predecessors.SequenceEqual([header])
        || !loop.Exit.Predecessors.SequenceEqual([header])
        || !loop.Region.SetEquals([header, body, loop.Latch])
        || loop.Region.Any(fn.AddressTakenBlocks().Contains)
        || loop.Region.Where(block => !ReferenceEquals(block, header))
          .SelectMany(block => block.Instructions)
          .Any(instruction => !IsSafeInstruction(instruction)
            || instruction.Users.Any(user => user.Parent is not { } parent || !loop.Region.Contains(parent)))
        || loop.Test.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;

    return new(loop, body, next, start, step);
  }

  private static bool IsSafeInstruction(IrInstruction instruction) => instruction switch {
    IrBr or IrGep or IrLoad or IrStore or IrSelect => true,
    IrCmp cmp => cmp.Lhs.Type.IsInteger,
    IrCast { Op: IrCastOp.Trunc or IrCastOp.SExt or IrCastOp.ZExt } => true,
    IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul
      or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor } => true,
    IrBinary { Op: IrBinaryOp.Shl or IrBinaryOp.LShr or IrBinaryOp.AShr, Rhs: IrConstantInt shift } binary
      => shift.Value >= 0 && shift.Value < binary.Type.Bits,
    _ => false,
  };

  private static Schedule? MatchSchedule(IrFunction fn, Candidate a, Candidate b) {
    var first = a.Loop;
    var second = b.Loop;
    if (!ReferenceEquals(first.Exit, second.Preheader)
        || first.Region.Overlaps(second.Region)
        || fn.AddressTakenBlocks().Contains(first.Exit)
        || second.Region.SelectMany(block => block.Instructions)
          .SelectMany(instruction => instruction.Operands)
          .OfType<IrInstruction>()
          .Any(instruction => instruction.Parent is { } parent && first.Region.Contains(parent)))
      return null;

    var schedule = GetSchedule(a, b);
    return schedule is not null
      && IrLoopDependenceAnalysis.CanFuse(fn, first, second, schedule.FirstOffset, schedule.SecondOffset)
      ? schedule : null;
  }

  private static Schedule? GetSchedule(Candidate a, Candidate b) {
    var sameStep = Equals(a.Loop.Counter.Type, b.Loop.Counter.Type) && a.Step.Value == b.Step.Value;
    if (a.Loop.Trips == b.Loop.Trips)
      return new(0, 0, sameStep && a.Start.Value == b.Start.Value, true);

    // A contained subrange must be an aligned subsequence of the outer progression. Prove the
    // mathematical endpoints, including the final increment, before replacing live-out counters.
    if (!sameStep || !TryFinal(a, out _) || !TryFinal(b, out _))
      return null;
    var difference = (Int128)b.Start.Value - a.Start.Value;
    if (difference % a.Step.Value != 0)
      return null;
    var offset = difference / a.Step.Value;
    if (offset >= 0 && offset + b.Loop.Trips <= a.Loop.Trips)
      return new(0, (long)offset, false, false);
    if (offset <= 0 && -offset + a.Loop.Trips <= b.Loop.Trips)
      return new((long)-offset, 0, false, false);
    return null;
  }

  private static bool TryFinal(Candidate candidate, out long final) {
    var value = (Int128)candidate.Start.Value + (Int128)candidate.Step.Value * candidate.Loop.Trips;
    var maximum = ((Int128)1 << (candidate.Loop.Counter.Type.Bits - 1)) - 1;
    final = 0;
    if (value < -maximum - 1 || value > maximum)
      return false;
    final = (long)value;
    return true;
  }

  private static void ApplyEqual(IrFunction fn, Candidate a, Candidate b, bool sameProgression) {
    var first = a.Loop;
    var second = b.Loop;

    if (sameProgression) {
      // The final values coincide as well, so one SSA counter suffices.
      second.Counter.ReplaceAllUsesWith(first.Counter);
    } else {
      second.Header.Remove(second.Counter);
      first.Header.AppendPhi(second.Counter);
      second.Counter.RenameIncomingBlock(second.Preheader, first.Preheader);
      second.Counter.RenameIncomingBlock(second.Latch, first.Latch);
    }

    MoveBody(b, first.Latch, skipNext: sameProgression, first.Latch.Terminator);

    RedirectExit(first, second);
    fn.RemoveBlock(first.Exit);
    foreach (var block in second.Region)
      fn.RemoveBlock(block);
  }

  private static void ApplyContained(IrFunction fn, Candidate a, Candidate b) {
    var first = a.Loop;
    var second = b.Loop;
    var outer = first.Trips > second.Trips ? a : b;
    var inner = ReferenceEquals(outer, a) ? b : a;
    var counter = first.Counter;
    var firstBody = NewBlock(fn, first.Header.Label + ".fused.first");
    var secondBody = NewBlock(fn, first.Header.Label + ".fused.second");
    var latch = NewBlock(fn, first.Header.Label + ".fused.latch");
    var guard = NewBlock(fn, first.Header.Label + ".fused.guard");

    // Outside their original loops the counters denote the original post-increment values, not the
    // current fused counter. Inside the bodies the aligned iteration uses that counter directly.
    ReplaceLiveOut(a);
    ReplaceLiveOut(b);
    second.Counter.ReplaceAllUsesWith(counter);
    MoveBody(a, firstBody, skipNext: true, null);
    MoveBody(b, secondBody, skipNext: true, null);

    counter.RemoveIncoming(first.Preheader);
    counter.AddIncoming(outer.Start, first.Preheader);
    counter.RenameIncomingBlock(first.Latch, latch);
    first.Latch.Remove(a.Next);
    latch.Append(a.Next);
    latch.Append(new IrBr(first.Header));

    var branch = (IrCondBr)first.Header.Terminator!;
    var test = first.Header.InsertBefore(new IrCmp(outer.Loop.Test.Pred, counter, outer.Loop.Test.Rhs), branch);
    branch.SetOperand(0, test);
    first.Test.EraseFromParent();
    branch.IfTrue = ReferenceEquals(inner, a) ? guard : firstBody;
    firstBody.Append(new IrBr(ReferenceEquals(inner, a) ? secondBody : guard));
    secondBody.Append(new IrBr(latch));

    var last = (long)((Int128)inner.Start.Value + (Int128)inner.Step.Value * (inner.Loop.Trips - 1));
    var builder = new IrBuilder(guard);
    var lower = builder.Cmp(IrCmpPred.Sge, counter, new IrConstantInt(counter.Type, Math.Min(inner.Start.Value, last)));
    var upper = builder.Cmp(IrCmpPred.Sle, counter, new IrConstantInt(counter.Type, Math.Max(inner.Start.Value, last)));
    builder.CondBr(builder.And(lower, upper), ReferenceEquals(inner, a) ? firstBody : secondBody,
      ReferenceEquals(inner, a) ? secondBody : latch);

    RedirectExit(first, second);
    fn.RemoveBlock(first.Exit);
    foreach (var block in first.Region.Where(block => !ReferenceEquals(block, first.Header)).Concat(second.Region))
      fn.RemoveBlock(block);
  }

  private static void ReplaceLiveOut(Candidate candidate) {
    TryFinal(candidate, out var final); // proved before the rewrite
    var loop = candidate.Loop;
    var value = new IrConstantInt(loop.Counter.Type, final);
    foreach (var user in loop.Counter.Users.ToList())
      if (user.Parent is not { } parent || !loop.Region.Contains(parent))
        user.ReplaceOperand(loop.Counter, value);
  }

  private static IrBasicBlock NewBlock(IrFunction fn, string prefix) {
    var index = 0;
    var label = prefix;
    while (fn.Blocks.Any(block => block.Label == label))
      label = $"{prefix}.{++index}";
    return fn.CreateBlock(label);
  }

  private static void MoveBody(Candidate candidate, IrBasicBlock target, bool skipNext, IrInstruction? before) {
    foreach (var block in new[] { candidate.Body, candidate.Loop.Latch }.Distinct())
      foreach (var instruction in block.Instructions.ToList()) {
        if (instruction.IsTerminator || (skipNext && ReferenceEquals(instruction, candidate.Next)))
          continue;
        block.Remove(instruction);
        if (before is null)
          target.Append(instruction);
        else
          target.InsertBefore(instruction, before);
      }
  }

  private static void RedirectExit(CountedLoop first, CountedLoop second) {
    ((IrCondBr)first.Header.Terminator!).IfFalse = second.Exit;
    foreach (var phi in second.Exit.Phis)
      phi.RenameIncomingBlock(second.Header, first.Header);
  }
}
