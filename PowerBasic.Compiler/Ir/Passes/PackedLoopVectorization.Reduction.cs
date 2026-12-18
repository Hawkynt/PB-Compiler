using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

public static partial class PackedLoopVectorization {

  private static bool TryRewriteReduction(IrModule module, IrAnalysisManager analyses, IrBasicBlock header, int lanes) {
    var function = analyses.Function;
    // Match the narrow, two-block native loop before asking the shared reduction analysis.
    if (header.Instructions.Count != 4 || header.Phis.ToArray() is not [var first, var second]
        || header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || !ReferenceEquals(header.Instructions[2], compare)
        || compare.Lhs is not IrPhi { Type: { IsInteger: true, Bits: 16 } } counter
        || compare.Rhs is not IrConstantInt { Value: var limit }
        || compare.Pred is not (IrCmpPred.Slt or IrCmpPred.Sle)
        || branch.IfTrue.Terminator is not IrBr back || !ReferenceEquals(back.Target, header))
      return false;
    var last = compare.Pred == IrCmpPred.Sle ? limit : limit - 1;
    if (last >= short.MaxValue || last < short.MinValue || CountedLoop.Match(function, header) is not { } loop
        || loop.Region.Count != 2 || loop.Trips < Math.Max(MinimumTrip, lanes) || loop.Trips > short.MaxValue
        || loop.Preheader.Terminator is not IrBr || loop.Latch.Predecessors.Count() != 1
        || !loop.TryConstantProgression(out var start, out var step) || step.Value != 1
        || last - start.Value + 1 != loop.Trips
        || function.AddressTakenBlocks().Overlaps(loop.Region))
      return false;
    var accumulator = ReferenceEquals(first, counter) ? second : first;
    if (ParallelReduction.TryMatch(loop, accumulator, analyses.Get(IrAnalyses.Reductions)) is not {
        Update: { Op: IrBinaryOp.Add } update, Input: IrLoad load, Identity: { Value: 0 }
      } reduction || accumulator.Type is not { IsInteger: true, Bits: 16 }
        || load.Type is not { IsInteger: true, Bits: 16 } || load.IsDeviceRead
        || !ReferenceEquals(load.Parent, loop.Latch) || !ReferenceEquals(update.Parent, loop.Latch)
        || compare.Users.Any(user => !ReferenceEquals(user, branch))
        || !IsPureReductionBody(loop, accumulator, load)
        || ReductionElement(load.Pointer, counter, start.Value, last) is not { } element)
      return false;
    RewriteReduction(module, function, loop, reduction, element, last + 1);
    return true;
  }

  private static bool IsPureReductionBody(CountedLoop loop, IrPhi accumulator, IrLoad load) {
    foreach (var instruction in loop.Latch.Instructions) {
      if (instruction is IrBr)
        continue;
      if (!ReferenceEquals(instruction, load) && instruction is not (
          IrBinary { Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.Shl, Type.IsInteger: true }
          or IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc }
          or IrGep))
        return false;
      if (instruction.Users.Any(user => !ReferenceEquals(user.Parent, loop.Latch)
          && !ReferenceEquals(user, loop.Counter) && !ReferenceEquals(user, accumulator)))
        return false;
    }
    return true;
  }

  private static Element? ReductionElement(IrValue pointer, IrPhi counter, long first, long last) {
    if (pointer is not IrGep { ElementType: null } gep || gep.Type.IsFarPointer)
      return null;
    var count = gep.BasePtr switch {
      IrAlloca { Allocated: { IsInteger: true, Bits: 16 } } slot => slot.Count,
      IrGlobalVariable { ValueType: { IsInteger: true, Bits: 16 } } global => global.Count,
      _ => 0,
    };
    if (count <= 0 || count > short.MaxValue
        || AffineEndpoints(gep.ByteOffset, counter, first, last) is not { } range
        || range.Last - range.First != 2 * (last - first)
        || range.First < 0 || range.Last + 2 > 2L * count)
      return null;
    return new(gep.BasePtr, range.First);
  }

  // Prove affine, wrap-free arithmetic over the entire interval, not just three sampled indices.
  // Each operation preserves affinity only when multiplication/shift has a constant factor.
  private static (long First, long Last)? AffineEndpoints(IrValue value, IrPhi counter, long first, long last) {
    if (value.Type is not { IsInteger: true, Bits: >= 8 and <= 32 } type)
      return null;
    (long First, long Last)? result = value switch {
      _ when ReferenceEquals(value, counter) => (first, last),
      IrConstantInt constant => (constant.Value, constant.Value),
      IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } cast
        when AffineEndpoints(cast.Value, counter, first, last) is { } source
          && (cast.Op != IrCastOp.ZExt || Math.Min(source.First, source.Last) >= 0)
          && (cast.Op != IrCastOp.SExt || !cast.Value.Type.IsUnsigned
            || Math.Max(source.First, source.Last) < 1L << (cast.Value.Type.Bits - 1)) => source,
      IrBinary binary when AffineEndpoints(binary.Lhs, counter, first, last) is { } left
        && AffineEndpoints(binary.Rhs, counter, first, last) is { } right => Combine(binary.Op, left, right),
      _ => null,
    };
    if (result is not { } range)
      return null;
    // Signed range is a conservative common subset for all integer interpretations.
    var bound = 1L << (type.Bits - 1);
    return Math.Min(range.First, range.Last) >= (type.IsUnsigned ? 0 : -bound)
      && Math.Max(range.First, range.Last) < bound ? range : null;
  }

  private static (long, long)? Combine(IrBinaryOp op, (long First, long Last) l, (long First, long Last) r)
    => op switch {
      IrBinaryOp.Add => (l.First + r.First, l.Last + r.Last),
      IrBinaryOp.Sub => (l.First - r.First, l.Last - r.Last),
      IrBinaryOp.Mul when l.First == l.Last || r.First == r.Last => (l.First * r.First, l.Last * r.Last),
      IrBinaryOp.Shl when r.First == r.Last && r.First is >= 0 and < 32
        => (l.First << (int)r.First, l.Last << (int)r.First),
      _ => null,
    };

  private static void RewriteReduction(IrModule module, IrFunction function, CountedLoop loop,
      IrParallelReduction reduction, Element element, long exitCounter) {
    const string label = "rt_packed16_sum";
    var kernel = module.FindFunction(label) ?? module.AddFunction(new IrFunction(label, IrType.I16,
      [new IrArgument(IrType.Ptr, 0, "a"), new IrArgument(IrType.I16, 1, "n")]));
    var preheader = loop.Preheader;
    var jump = preheader.Terminator!;
    var address = preheader.InsertBefore(new IrGep(element.Base, new IrConstantInt(IrType.I32, element.Offset)), jump);
    var sum = preheader.InsertBefore(new IrCall(IrType.I16, kernel,
      [address, new IrConstantInt(IrType.I16, loop.Trips)]), jump);
    var final = preheader.InsertBefore(new IrBinary(IrBinaryOp.Add, reduction.InitialValue, sum), jump);
    var counter = new IrConstantInt(loop.Counter.Type, exitCounter);
    foreach (var phi in loop.Exit.Phis.ToList())
      if (phi.IncomingFrom(loop.Header) is { } incoming) {
        phi.RemoveIncoming(loop.Header);
        phi.AddIncoming(incoming, preheader);
      }
    loop.Counter.ReplaceAllUsesWith(counter);
    reduction.Accumulator.ReplaceAllUsesWith(final);
    ((IrBr)jump).Target = loop.Exit;
    function.RemoveBlock(loop.Latch);
    function.RemoveBlock(loop.Header);
  }
}
