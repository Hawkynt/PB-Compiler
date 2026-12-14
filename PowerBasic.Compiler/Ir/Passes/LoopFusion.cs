using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0062 — fuse adjacent counted loops without changing observable value or memory order.</summary>
public static class LoopFusion {

  private sealed record Candidate(CountedLoop Loop, IrBasicBlock Body, IrBinary Next, IrConstantInt Start,
    IrConstantInt Step);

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
          && CanFuse(fn, first, second)) {
        Apply(fn, first, second);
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

  private static bool CanFuse(IrFunction fn, Candidate a, Candidate b) {
    var first = a.Loop;
    var second = b.Loop;
    if (!ReferenceEquals(first.Exit, second.Preheader)
        || first.Trips != second.Trips
        || !Equals(first.Counter.Type, second.Counter.Type)
        || a.Start.Value != b.Start.Value || a.Step.Value != b.Step.Value
        || first.Region.Overlaps(second.Region)
        || fn.AddressTakenBlocks().Contains(first.Exit)
        || second.Region.SelectMany(block => block.Instructions)
          .SelectMany(instruction => instruction.Operands)
          .OfType<IrInstruction>()
          .Any(instruction => instruction.Parent is { } parent && first.Region.Contains(parent)))
      return false;
    return IrLoopDependenceAnalysis.CanFuse(fn, first, second);
  }

  private static void Apply(IrFunction fn, Candidate a, Candidate b) {
    var first = a.Loop;
    var second = b.Loop;

    // Identical progressions end at the same value as well as agree inside the body. The second
    // counter can be replaced everywhere, including live-out uses after the two loops.
    second.Counter.ReplaceAllUsesWith(first.Counter);
    foreach (var block in new[] { b.Body, second.Latch }.Distinct())
      foreach (var instruction in block.Instructions.ToList()) {
        if (instruction.IsTerminator || ReferenceEquals(instruction, b.Next))
          continue;
        block.Remove(instruction);
        first.Latch.InsertBefore(instruction, first.Latch.Terminator!);
      }

    ((IrCondBr)first.Header.Terminator!).IfFalse = second.Exit;
    foreach (var phi in second.Exit.Phis)
      phi.RenameIncomingBlock(second.Header, first.Header);

    fn.RemoveBlock(first.Exit);
    foreach (var block in second.Region)
      fn.RemoveBlock(block);
  }
}
