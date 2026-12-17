using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0123: distribute a straight-line counted loop without reversing any dependence.</summary>
public static class LoopDistribution {

  private const int _MIN_TRIPS = 8;
  private const int _PRESSURE_THRESHOLD = 5;

  private sealed record Partition(HashSet<IrInstruction> First, HashSet<IrInstruction> Second);

  /// <summary>Splits profitable loops; returns the number of original loops split.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm || fn.IsDeclaration)
      return 0;

    var changed = 0;
    foreach (var header in fn.Blocks.ToArray())
      if (TryMatch(fn, header) is { } loop && FindPartition(fn, loop) is { } partition) {
        Apply(fn, loop, partition);
        ++changed;
      }
    return changed;
  }

  private static CountedLoop? TryMatch(IrFunction fn, IrBasicBlock header) {
    if (header.IsSourceEmptyLoopHeader || CountedLoop.Match(fn, header) is not { } loop
        || loop.Trips < _MIN_TRIPS || !loop.RunsItsFullCount(fn)
        || header.Instructions.Count != 3 || !ReferenceEquals(header.Instructions[0], loop.Counter)
        || !ReferenceEquals(header.Instructions[1], loop.Test)
        || header.Terminator is not IrCondBr branch || !HasStraightBody(loop, branch.IfTrue)
        || loop.Latch.Predecessors.Count() != 1
        || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, header)
        || loop.Preheader.Terminator is not IrBr || loop.Counter.IncomingBlocks.Count != 2
        || !loop.TryConstantProgression(out var start, out var step)
        || !loop.Counter.Type.Signed || loop.Counter.Type.Bits >= 64
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary next
        || !ReferenceEquals(next.Parent, loop.Latch)
        || loop.Test.Users.Any(user => !ReferenceEquals(user, branch))
        || next.Users.Any(user => !ReferenceEquals(user, loop.Counter))
        || loop.Region.Any(fn.AddressTakenBlocks().Contains))
      return null;

    // Duplicating the control is valid only for a wrap-free progression, including the final step.
    try {
      var final = checked(start.Value + checked(step.Value * loop.Trips));
      var range = ValueRange.OfType(loop.Counter.Type);
      if (loop.Test.Rhs is not IrConstantInt limit || !range.Contains(limit.Value)
          || !range.Contains(start.Value) || !range.Contains(step.Value) || !range.Contains(final))
        return null;
    } catch (OverflowException) {
      return null;
    }
    return loop;
  }

  private static bool HasStraightBody(CountedLoop loop, IrBasicBlock body) {
    if (ReferenceEquals(body, loop.Latch))
      return loop.Region.SetEquals([loop.Header, body]);

    return loop.Region.SetEquals([loop.Header, body, loop.Latch])
      && body.Predecessors.Count() == 1
      && body.Terminator is IrBr jump && ReferenceEquals(jump.Target, loop.Latch)
      && loop.Latch.Instructions.Count == 2;
  }

  private static IrBasicBlock BodyOf(CountedLoop loop) => ((IrCondBr)loop.Header.Terminator!).IfTrue;

  private static Partition? FindPartition(IrFunction fn, CountedLoop loop) {
    var next = loop.Counter.IncomingFrom(loop.Latch);
    var body = BodyOf(loop).Instructions.Where(i => !i.IsTerminator && !ReferenceEquals(i, next)).ToArray();
    if (body.Any(i => !IsSupported(i) || i.Users.Any(user => !body.Contains(user))))
      return null;

    var stores = body.OfType<IrStore>().ToArray();
    if (stores.Length < 2 || IrLoopDependenceAnalysis.Analyze(fn, loop.Header) is not { IsComplete: true } facts
        || !IrLoopDependenceAnalysis.AreWithinFixedObjects(loop, facts.Accesses))
      return null;

    for (var split = 1; split < stores.Length; ++split) {
      var first = Collect(body, stores.Take(split));
      var second = Collect(body, stores.Skip(split));
      // Shared arithmetic may be recomputed, but shared loads may have read a different memory state.
      if (first.Intersect(second).Any(i => !IrEffects.ForInstruction(i).CanSpeculate)
          || body.Any(i => !first.Contains(i) && !second.Contains(i))
          || facts.Dependences.Any(d => second.Contains(d.Source.Instruction) && first.Contains(d.Sink.Instruction)))
        continue;

      if (IsVectorCandidate(loop, first, facts) || IsVectorCandidate(loop, second, facts)
          || ReducesPressure(body, first, second))
        return new(first, second);
    }
    return null;
  }

  private static bool IsSupported(IrInstruction instruction) {
    // Whitelist the cloner's ordinary, non-trapping scalar instructions and normal RAM accesses.
    return instruction switch {
      IrLoad or IrStore => IrEffects.ForInstruction(instruction).Effects
        is IrEffectKind.ReadsMemory or IrEffectKind.WritesMemory,
      IrBinary or IrCmp or IrCast or IrGep or IrSelect or IrCall
        => IrEffects.ForInstruction(instruction).CanSpeculate,
      _ => false,
    };
  }

  private static HashSet<IrInstruction> Collect(IrInstruction[] body, IEnumerable<IrStore> roots) {
    var members = body.ToHashSet();
    var result = new HashSet<IrInstruction>();
    var pending = new Stack<IrInstruction>(roots);
    while (pending.TryPop(out var instruction)) {
      if (!result.Add(instruction))
        continue;
      foreach (var operand in instruction.Operands.OfType<IrInstruction>())
        if (members.Contains(operand))
          pending.Push(operand);
    }
    return result;
  }

  private static bool IsVectorCandidate(CountedLoop loop, HashSet<IrInstruction> partition,
      IrLoopDependenceInfo facts) {
    if (loop.Counter.Type.Bits != 16 || loop.Test.Pred is not (IrCmpPred.Slt or IrCmpPred.Sle)
        || !loop.TryConstantProgression(out _, out var step) || step.Value != 1
        || facts.Dependences.Any(d => d.Distance != 0 && partition.Contains(d.Source.Instruction)
          && partition.Contains(d.Sink.Instruction)))
      return false;
    return partition.OfType<IrStore>().ToArray() is [{
      Value: IrBinary { Type: { IsInteger: true, Bits: 16 },
        Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor,
        Lhs: IrLoad, Rhs: IrLoad }
    }] && partition.OfType<IrLoad>().Count() == 2
      && partition.All(i => i is IrStore or IrLoad or IrBinary or IrCast or IrGep);
  }

  private static bool ReducesPressure(IrInstruction[] body, HashSet<IrInstruction> first,
      HashSet<IrInstruction> second) {
    var original = PeakLive(body, body.ToHashSet());
    return original >= _PRESSURE_THRESHOLD
      && Math.Max(PeakLive(body, first), PeakLive(body, second)) < original;
  }

  private static int PeakLive(IrInstruction[] body, HashSet<IrInstruction> members) {
    var live = new HashSet<IrInstruction>();
    var peak = 0;
    foreach (var instruction in body.Reverse()) {
      if (!members.Contains(instruction))
        continue;
      live.Remove(instruction);
      foreach (var operand in instruction.Operands.OfType<IrInstruction>())
        if (members.Contains(operand))
          live.Add(operand);
      peak = Math.Max(peak, live.Count);
    }
    return peak;
  }

  private static void Apply(IrFunction fn, CountedLoop loop, Partition partition) {
    var next = (IrInstruction)loop.Counter.IncomingFrom(loop.Latch)!;
    var bridge = fn.CreateBlock($"distribution.{loop.Header.ProfileId}.pre");
    var sourceBody = BodyOf(loop);
    IrBasicBlock[] blocks = ReferenceEquals(sourceBody, loop.Latch)
      ? [loop.Header, loop.Latch] : [loop.Header, sourceBody, loop.Latch];
    var clones = IrCloner.Clone(fn, blocks, [],
      $"distribution.{loop.Header.ProfileId}.", out var values);
    var header = clones[loop.Header];

    // The first loop's counter already dominates all original exit uses and has the same final
    // value. Only the exit edge changes; the second loop restarts from the original initial value.
    ((IrCondBr)loop.Header.Terminator!).IfFalse = bridge;
    bridge.Append(new IrBr(header));
    ((IrPhi)values[loop.Counter]).RenameIncomingBlock(loop.Preheader, bridge);
    foreach (var phi in loop.Exit.Phis)
      phi.RenameIncomingBlock(loop.Header, header);

    var instructions = sourceBody.Instructions.ToArray();
    foreach (var instruction in instructions.Reverse()) {
      if (instruction.IsTerminator || ReferenceEquals(instruction, next))
        continue;
      if (!partition.First.Contains(instruction))
        instruction.EraseFromParent();
      if (!partition.Second.Contains(instruction))
        ((IrInstruction)values[instruction]).EraseFromParent();
    }
  }
}
