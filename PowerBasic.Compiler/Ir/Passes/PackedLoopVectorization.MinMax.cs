using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

public static partial class PackedLoopVectorization {
  private sealed record MinMaxLoop(CountedLoop Loop, IrPhi Accumulator, IrValue Seed,
    IrValue Root, long Offset, long FinalCounter, bool IsMax);

  private static bool TryRewriteMinMax(IrModule module, IrFunction function, IrBasicBlock header, int lanes) {
    if (MatchMinMax(function, header, lanes) is not { } match)
      return false;

    var loop = match.Loop;
    var name = match.IsMax ? "rt_packed16_reduce_max" : "rt_packed16_reduce_min";
    var kernel = module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, IrType.I16,
      [new IrArgument(IrType.Ptr, 0, "source"), new IrArgument(IrType.I16, 1, "seed"),
       new IrArgument(IrType.I16, 2, "count")]));
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    var address = preheader.InsertBefore(new IrGep(match.Root, new IrConstantInt(IrType.I32, match.Offset)), jump);
    var result = preheader.InsertBefore(new IrCall(IrType.I16, kernel,
      [address, match.Seed, new IrConstantInt(IrType.I16, loop.Trips)]), jump);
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
    function.RemoveBlock(loop.Latch);
    function.RemoveBlock(header);
    return true;
  }

  private static MinMaxLoop? MatchMinMax(IrFunction function, IrBasicBlock header, int lanes) {
    if (header.Instructions.Count != 4
        || header.Terminator is not IrCondBr { Condition: IrCmp {
          Pred: IrCmpPred.Slt or IrCmpPred.Sle, Lhs: IrPhi { Type: { IsInteger: true, Signed: true, Bits: 16 } },
          Rhs: IrConstantInt { Value: var limit } } test } branch
        || header.Phis.Count() != 2 || limit is < short.MinValue or > short.MaxValue)
      return null;
    if (CountedLoop.Match(function, header) is not { } loop || loop.Region.Count != 2
        || !ReferenceEquals(branch.IfTrue, loop.Latch) || loop.Latch.Predecessors.Count() != 1
        || loop.Preheader.Terminator is not IrBr || loop.Latch.Terminator is not IrBr
        || loop.Region.Any(function.AddressTakenBlocks().Contains)
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1)
      return null;
    var last = test.Pred == IrCmpPred.Sle ? limit : limit - 1;
    if (start.Value is < short.MinValue or > short.MaxValue || last >= short.MaxValue
        || last - start.Value + 1 != loop.Trips || loop.Trips < Math.Max(MinimumTrip, lanes)
        || loop.Trips > short.MaxValue)
      return null;

    var accumulator = header.Phis.Single(phi => !ReferenceEquals(phi, loop.Counter));
    if (accumulator.Type != IrType.I16 || accumulator.IncomingFrom(loop.Preheader) is not { } seed
        || accumulator.IncomingFrom(loop.Latch) is not IrSelect { Condition: IrCmp compare } select
        || !ReferenceEquals(select.Parent, loop.Latch) || !ReferenceEquals(compare.Parent, loop.Latch)
        || test.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;

    var candidate = ReferenceEquals(compare.Lhs, accumulator) ? compare.Rhs
      : ReferenceEquals(compare.Rhs, accumulator) ? compare.Lhs : null;
    if (candidate is not IrLoad { Type: { IsInteger: true, Signed: true, Bits: 16 } } load
        || !ReferenceEquals(load.Parent, loop.Latch) || MatchExtremum(select, compare) is not { } isMax
        || !IsReductionBody(loop, accumulator, load, select, compare)
        || !IrLoopDependenceAnalysis.TryContiguousRead(function, loop, load, out var root, out var offset))
      return null;
    return new(loop, accumulator, seed, root, offset, last + 1, isMax);
  }

  private static bool? MatchExtremum(IrSelect select, IrCmp compare) {
    var direct = ReferenceEquals(select.IfTrue, compare.Lhs) && ReferenceEquals(select.IfFalse, compare.Rhs);
    var swapped = ReferenceEquals(select.IfTrue, compare.Rhs) && ReferenceEquals(select.IfFalse, compare.Lhs);
    if (!direct && !swapped)
      return null;
    return compare.Pred switch {
      IrCmpPred.Sgt or IrCmpPred.Sge => direct,
      IrCmpPred.Slt or IrCmpPred.Sle => swapped,
      _ => null,
    };
  }

  private static bool IsReductionBody(CountedLoop loop, IrPhi accumulator, IrLoad load,
      IrSelect select, IrCmp compare) {
    foreach (var instruction in loop.Latch.Instructions) {
      if (instruction is IrBr)
        continue;
      if (!ReferenceEquals(instruction, load) && !ReferenceEquals(instruction, select)
          && !ReferenceEquals(instruction, compare)
          && instruction is not (IrGep or IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc }
            or IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl }))
        return false;
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, loop.Latch)
          && !ReferenceEquals(user, loop.Counter) && !ReferenceEquals(user, accumulator)))
        return false;
    }
    return true;
  }
}
