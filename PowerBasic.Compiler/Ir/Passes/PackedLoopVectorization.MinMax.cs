using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

public static partial class PackedLoopVectorization {
  private sealed record MinMaxLoop(CountedLoop Loop, IrPhi Accumulator, IrValue Seed,
    IrValue Root, long Offset, long FinalCounter, bool IsMax);

  private static bool TryRewriteMinMax(IrModule module, IrFunction function, IrBasicBlock header, int lanes) {
    if (MatchMinMax(function, header, lanes) is not { } match)
      return false;

    var loop = match.Loop;
    var type = match.Accumulator.Type;
    var kind = type.Bits == 16 && type.Signed ? "16" : $"{type.Bits}{(type.Signed ? "s" : "u")}";
    var name = $"rt_packed{kind}_reduce_{(match.IsMax ? "max" : "min")}";
    // The DOS runtime's ABI passes and returns words even for a byte accumulator.
    var word = type.Bits == 8 ? IrType.I16 : type;
    var kernel = module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, word,
      [new IrArgument(IrType.Ptr, 0, "source"), new IrArgument(word, 1, "seed"),
       new IrArgument(IrType.I16, 2, "count")]));
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    var address = preheader.InsertBefore(new IrGep(match.Root, new IrConstantInt(IrType.I32, match.Offset)), jump);
    IrValue seed = type.Bits == 8 ? preheader.InsertBefore(new IrCast(IrCastOp.ZExt, match.Seed, word), jump) : match.Seed;
    IrValue result = preheader.InsertBefore(new IrCall(word, kernel,
      [address, seed, new IrConstantInt(IrType.I16, loop.Trips)]), jump);
    if (type.Bits == 8)
      result = preheader.InsertBefore(new IrCast(IrCastOp.Trunc, result, type), jump);
    var final = new IrConstantInt(loop.Counter.Type, match.FinalCounter);

    foreach (var phi in loop.Exit.Phis.ToList()) {
      if (phi.IncomingFrom(header) is not { } incoming)
        continue;
      phi.RemoveIncoming(header);
      phi.AddIncoming(ReferenceEquals(incoming, loop.Counter) ? final
        : ReferenceEquals(incoming, match.Accumulator) ? result : incoming, preheader);
    }
    loop.Counter.ReplaceAllUsesWith(final);
    match.Accumulator.ReplaceAllUsesWith(result);
    ((IrBr)jump).Target = loop.Exit;
    foreach (var block in loop.Region)
      function.RemoveBlock(block);
    return true;
  }

  private static MinMaxLoop? MatchMinMax(IrFunction function, IrBasicBlock header, int lanes) {
    if (header.Instructions.Count != 4
        || header.Terminator is not IrCondBr { Condition: IrCmp {
          Pred: IrCmpPred.Slt or IrCmpPred.Sle, Lhs: IrPhi { Type: { IsInteger: true, Signed: true, Bits: 16 } },
          Rhs: IrConstantInt { Value: var limit } } test } branch
        || header.Phis.Count() != 2 || limit is < short.MinValue or > short.MaxValue)
      return null;
    var last = test.Pred == IrCmpPred.Sle ? limit : limit - 1;
    if (last >= short.MaxValue || CountedLoop.Match(function, header) is not { } loop
        || loop.Preheader.Terminator is not IrBr || loop.Latch.Terminator is not IrBr
        || loop.Region.Any(function.AddressTakenBlocks().Contains)
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1
        || start.Value is < short.MinValue or > short.MaxValue
        || last - start.Value + 1 != loop.Trips || loop.Trips > short.MaxValue)
      return null;

    var accumulator = header.Phis.Single(phi => !ReferenceEquals(phi, loop.Counter));
    if (accumulator.Type is not { IsInteger: true, Bits: 8 or 16 }
        || loop.Trips < Math.Max(MinimumTrip, lanes * 16 / accumulator.Type.Bits)
        || accumulator.IncomingFrom(loop.Preheader) is not { } seed
        || accumulator.IncomingFrom(loop.Latch) is not IrInstruction update
        || test.Users.Any(user => !ReferenceEquals(user, branch))
        || MatchReduction(function, loop, branch, accumulator, update) is not { } reduction)
      return null;
    return new(loop, accumulator, seed, reduction.Root, reduction.Offset, last + 1, reduction.IsMax);
  }

  private sealed record Reduction(IrValue Root, long Offset, bool IsMax);

  private static Reduction? MatchReduction(IrFunction function, CountedLoop loop, IrCondBr headerBranch,
      IrPhi accumulator, IrInstruction update) {
    var visited = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) { loop.Header };
    IrCmp compare;
    IrValue whenTrue, whenFalse;
    if (update is IrSelect { Condition: IrCmp selected } select) {
      if (!Trace(headerBranch.IfTrue, loop.Header, loop.Header, visited, out var last)
          || !ReferenceEquals(last, loop.Latch))
        return null;
      (compare, whenTrue, whenFalse) = (selected, select.IfTrue, select.IfFalse);
    } else if (update is IrPhi phi && phi.Parent is { } merge && !ReferenceEquals(merge, loop.Header)) {
      if (!MatchConditional(loop, headerBranch, phi, merge, visited, out var conditional))
        return null;
      (compare, whenTrue, whenFalse) = conditional;
    } else
      return null;

    if (!visited.SetEquals(loop.Region) || compare.Parent is not { } compareBlock || !visited.Contains(compareBlock)
        || update.Parent is not { } updateBlock || !visited.Contains(updateBlock))
      return null;
    var candidate = ReferenceEquals(compare.Lhs, accumulator) ? compare.Rhs
      : ReferenceEquals(compare.Rhs, accumulator) ? compare.Lhs : null;
    if (candidate is not IrLoad load || load.Type != accumulator.Type
        || load.Parent is not { } loadBlock || !visited.Contains(loadBlock)
        || !IrLoopDependenceAnalysis.TryContiguousRead(function, loop, load, out var root, out var offset))
      return null;

    // The source IF may read the winning element again. With no intervening writes or effects,
    // a second proven read of the same element is the same value.
    var loads = new HashSet<IrLoad>(ReferenceEqualityComparer.Instance) { load };
    IrValue? Normalize(IrValue value) {
      if (ReferenceEquals(value, accumulator))
        return accumulator;
      if (value is not IrLoad other || other.Type != load.Type
          || !IrLoopDependenceAnalysis.TryContiguousRead(function, loop, other, out var otherRoot, out var otherOffset)
          || !ReferenceEquals(root, otherRoot) || offset != otherOffset)
        return null;
      loads.Add(other);
      return load;
    }

    var t = Normalize(whenTrue);
    var f = Normalize(whenFalse);
    if (t is null || f is null || MatchExtremum(compare, t, f, accumulator.Type.Signed) is not { } isMax
        || !IsReductionBody(loop, accumulator, loads, update, compare))
      return null;
    return new(root, offset, isMax);
  }

  private static bool MatchConditional(CountedLoop loop, IrCondBr headerBranch, IrPhi phi, IrBasicBlock merge,
      HashSet<IrBasicBlock> visited, out (IrCmp Compare, IrValue True, IrValue False) result) {
    result = default;
    var decisions = loop.Region.Where(block => !ReferenceEquals(block, loop.Header)
      && block.Terminator is IrCondBr).ToArray();
    if (decisions is not [var decision]
        || decision.Terminator is not IrCondBr { Condition: IrCmp comparison } branch
        || !Trace(headerBranch.IfTrue, decision, loop.Header, visited, out var predecessor)
        || !SinglePredecessor(decision, predecessor) || !visited.Add(decision)
        || !Trace(branch.IfTrue, merge, decision, visited, out var t)
        || !Trace(branch.IfFalse, merge, decision, visited, out var f)
        || ReferenceEquals(t, f) || merge.Predecessors.Count() != 2
        || !merge.Predecessors.Contains(t) || !merge.Predecessors.Contains(f)
        || !visited.Add(merge) || phi.IncomingBlocks.Count != 2
        || phi.IncomingFrom(t) is not { } tv || phi.IncomingFrom(f) is not { } fv
        || merge.Terminator is not IrBr next
        || !Trace(next.Target, loop.Header, merge, visited, out var latch)
        || !ReferenceEquals(latch, loop.Latch))
      return false;
    result = (comparison, tv, fv);
    return true;
  }

  private static bool Trace(IrBasicBlock block, IrBasicBlock stop, IrBasicBlock previous,
      HashSet<IrBasicBlock> visited, out IrBasicBlock last) {
    last = previous;
    while (!ReferenceEquals(block, stop)) {
      if (!visited.Add(block) || !SinglePredecessor(block, last) || block.Terminator is not IrBr jump)
        return false;
      last = block;
      block = jump.Target;
    }
    return true;
  }

  private static bool SinglePredecessor(IrBasicBlock block, IrBasicBlock expected)
    => block.Predecessors.Count() == 1 && block.Predecessors.Contains(expected);

  private static bool? MatchExtremum(IrCmp compare, IrValue whenTrue, IrValue whenFalse, bool signed) {
    var direct = ReferenceEquals(whenTrue, compare.Lhs) && ReferenceEquals(whenFalse, compare.Rhs);
    var swapped = ReferenceEquals(whenTrue, compare.Rhs) && ReferenceEquals(whenFalse, compare.Lhs);
    if (!direct && !swapped)
      return null;
    return compare.Pred switch {
      IrCmpPred.Sgt or IrCmpPred.Sge when signed => direct,
      IrCmpPred.Slt or IrCmpPred.Sle when signed => swapped,
      IrCmpPred.Ugt or IrCmpPred.Uge when !signed => direct,
      IrCmpPred.Ult or IrCmpPred.Ule when !signed => swapped,
      _ => null,
    };
  }

  private static bool IsReductionBody(CountedLoop loop, IrPhi accumulator, HashSet<IrLoad> loads,
      IrInstruction update, IrCmp compare) {
    foreach (var block in loop.Region) {
      if (ReferenceEquals(block, loop.Header))
        continue;
      foreach (var instruction in block.Instructions) {
        if (instruction is IrBr or IrCondBr)
          continue;
        if (!(instruction is IrLoad load && loads.Contains(load))
            && !ReferenceEquals(instruction, update) && !ReferenceEquals(instruction, compare)
            && instruction is not (IrGep or IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc }
              or IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl }))
          return false;
        if (instruction.Users.Any(user => (user.Parent is null || !loop.Region.Contains(user.Parent))
            && !ReferenceEquals(user, loop.Counter) && !ReferenceEquals(user, accumulator)))
          return false;
      }
    }
    return true;
  }
}
