using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0120: split an exact integer fold into four independent scalar dependency chains.</summary>
public static class MultipleAccumulators {

  private const int _LANES = 4;
  private const int _MAX_BODY_INSTRUCTIONS = 16;

  /// <summary>Splits profitable, straight-line counted reductions; returns the number of loops changed.</summary>
  public static int Run(IrFunction fn, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(cost);
    if (!cost.PreferMultipleAccumulators || fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changed = 0;
    foreach (var group in ParallelReduction.Analyze(fn).GroupBy(reduction => reduction.Header).ToArray()) {
      if (group.Count() != 1)
        continue;
      var reduction = group.Single();
      if (CountedLoop.Match(fn, reduction.Header) is not { } loop || !CanSplit(fn, loop, reduction))
        continue;
      Split(fn, loop, reduction);
      ++changed;
    }
    return changed;
  }

  private static bool CanSplit(IrFunction fn, CountedLoop loop, IrParallelReduction reduction) {
    if (loop.Trips < 32 || loop.Trips % _LANES != 0 || loop.Header.IsSourceEmptyLoopHeader
        || loop.Region.Count != 2 || !loop.RunsItsFullCount(fn))
      return false;
    if (loop.Header.Terminator is not IrCondBr branch || !ReferenceEquals(branch.IfTrue, loop.Latch)
        || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, loop.Header)
        || loop.Latch.Predecessors.Count() != 1 || loop.Preheader.Terminator is not IrBr
        || loop.Header.Instructions.Count != 4 || loop.Header.Phis.Count() != 2
        || loop.Test.Users.Count != 1 || !ReferenceEquals(loop.Test.Users[0], branch))
      return false;
    if (reduction.Accumulator.Type.Bits is not (16 or 32) || loop.Latch.Phis.Any()
        || !ReferenceEquals(reduction.Update.Parent, loop.Latch)
        || loop.Latch.Instructions.Count > _MAX_BODY_INSTRUCTIONS
        || fn.AddressTakenBlocks().Overlaps(loop.Region))
      return false;

    // Keep input evaluation order and decline calls (including checked arithmetic), stores and
    // other effects. Every body result must be local or feed a header phi.
    foreach (var instruction in loop.Latch.Instructions) {
      if (instruction is not (IrBinary or IrCast or IrGep or IrLoad or IrCmp or IrSelect or IrBr))
        return false;
      if (instruction.Users.Any(user => user.Parent != loop.Latch && user.Parent != loop.Header))
        return false;
    }
    return loop.Counter.IncomingFrom(loop.Latch) is IrBinary next
      && ReferenceEquals(next.Parent, loop.Latch);
  }

  private static void Split(IrFunction fn, CountedLoop loop, IrParallelReduction reduction) {
    var header = loop.Header;
    var body = loop.Latch;
    var accumulator = reduction.Accumulator;
    var outsideUsers = accumulator.Users.Where(user => !loop.Region.Contains(user.Parent!)).ToArray();
    var lanes = new IrPhi[_LANES];
    lanes[0] = accumulator;
    for (var lane = 1; lane < _LANES; ++lane) {
      lanes[lane] = header.AppendPhi(new IrPhi(accumulator.Type));
      lanes[lane].AddIncoming(reduction.Identity, loop.Preheader);
    }

    var nextCounter = loop.Counter.IncomingFrom(body)!;
    // Clone the original body each time, not the growing group. Keep the clones in their original
    // evaluation order, with only the reduction phi and induction value remapped.
    var copies = new List<IrBasicBlock>();
    for (var lane = 1; lane < _LANES; ++lane) {
      var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance) {
        [loop.Counter] = nextCounter,
        [accumulator] = lanes[lane],
      };
      var clone = IrCloner.Clone(fn, [body], seed, $"acc{lane}.")[body];
      copies.Add(clone);
      nextCounter = seed[loop.Counter.IncomingFrom(body)!];
      lanes[lane].AddIncoming(seed[reduction.Update], body);
    }
    foreach (var clone in copies) {
      foreach (var instruction in clone.Instructions.Where(instruction => !instruction.IsTerminator).ToArray()) {
        clone.Remove(instruction);
        body.InsertBefore(instruction, body.Terminator!);
      }
      fn.RemoveBlock(clone);
    }
    loop.Counter.RemoveIncoming(body);
    loop.Counter.AddIncoming(nextCounter, body);

    // Combine on the actual exit edge, not in the header on every iteration or on another
    // predecessor's path into the exit. Repair both ordinary uses and edge-specific phi uses.
    var combine = fn.CreateBlock("acc.combine." + header.Label);
    var left = combine.Append(new IrBinary(reduction.Update.Op, lanes[0], lanes[1]));
    var right = combine.Append(new IrBinary(reduction.Update.Op, lanes[2], lanes[3]));
    var result = combine.Append(new IrBinary(reduction.Update.Op, left, right));
    combine.Append(new IrBr(loop.Exit));
    foreach (var user in outsideUsers)
      user.ReplaceOperand(accumulator, result);
    foreach (var phi in loop.Exit.Phis)
      phi.RenameIncomingBlock(header, combine);
    header.Terminator!.EraseFromParent();
    header.Append(new IrCondBr(loop.Test, body, combine));
  }
}
