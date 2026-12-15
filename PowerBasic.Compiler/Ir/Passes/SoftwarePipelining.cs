using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0128: a fixed two-stage compute/store software pipeline for independent word loops.</summary>
public static class SoftwarePipelining {

  private const int _MIN_TRIPS = 8;
  private const int _MAX_STAGE_INSTRUCTIONS = 16;

  /// <summary>Fills and drains a bounded pipeline where the target and dependence proof permit it.</summary>
  public static int Run(IrFunction function, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(cost);
    if (!cost.PreferSoftwarePipelining || function.HasErrorHandler || function.HasInlineAsm)
      return 0;

    var changed = 0;
    foreach (var header in function.Blocks.ToArray())
      if (Match(function, header) is { } loop) {
        Rewrite(function, loop);
        ++changed;
      }
    if (changed > 0)
      Dce.Run(function);                         // the old destination computation no longer has a consumer
    return changed;
  }

  private sealed record Pipeline(CountedLoop Loop, IrConstantInt Start, IrBinary Next, IrStore Store);

  private static Pipeline? Match(IrFunction function, IrBasicBlock header) {
    if (header.IsSourceEmptyLoopHeader || header.Instructions.Count != 3
        || header.Instructions[0] is not IrPhi { Type: { IsInteger: true, Signed: true, Bits: 16 } } counter
        || header.Terminator is not IrCondBr { Condition: IrCmp compare } branch
        || !ReferenceEquals(header.Instructions[1], compare)
        || compare.Pred is not (IrCmpPred.Slt or IrCmpPred.Sle)
        || compare.Rhs is not IrConstantInt { Value: >= short.MinValue and < short.MaxValue }
        || compare.Users.Any(user => !ReferenceEquals(user, branch)))
      return null;

    var body = branch.IfTrue;
    if (body.Terminator is not IrBr back || !ReferenceEquals(back.Target, header)
        || body.Predecessors.Count() != 1 || body.Instructions.Count > _MAX_STAGE_INSTRUCTIONS + 3
        || body.Instructions.Count < 4 || body.Instructions[^3] is not IrStore store
        || body.Instructions[^2] is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(counter.IncomingFrom(body), next)
        || next.Users.Any(user => !ReferenceEquals(user, counter))
        || store.Value.Type is not { IsInteger: true, Bits: 16 })
      return null;

    if (CountedLoop.Match(function, header) is not { Trips: >= _MIN_TRIPS } loop
        || !ReferenceEquals(loop.Latch, body) || loop.Preheader.Terminator is not IrBr
        || !loop.TryConstantProgression(out var start, out _)
        || start.Value is < short.MinValue or >= short.MaxValue
        || !loop.RunsItsFullCount(function))
      return null;

    var addressed = function.AddressTakenBlocks();
    if (addressed.Contains(header) || addressed.Contains(body))
      return null;

    var stage = body.Instructions.Take(body.Instructions.Count - 3).ToArray();
    if (stage.OfType<IrLoad>().Count() is < 1 or > 2
        || stage.Any(instruction => !IsSafe(instruction)
          || instruction.Users.Any(user => !ReferenceEquals(user.Parent, body))))
      return null;
    if (!IrLoopDependenceAnalysis.HasIndependentInBoundsWordAccesses(function, loop))
      return null;
    return new(loop, start, next, store);
  }

  private static bool IsSafe(IrInstruction instruction) => instruction switch {
    IrLoad { IsDeviceRead: false, Type: { IsInteger: true, Bits: 16 } } => true,
    IrGep { Type.IsFarPointer: false } => true,
    IrBinary { Type: { IsInteger: true, Bits: 16 or 32 },
      Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.Mul or IrBinaryOp.And or IrBinaryOp.Or
        or IrBinaryOp.Xor or IrBinaryOp.Shl or IrBinaryOp.LShr or IrBinaryOp.AShr } => true,
    IrCast { Type: { IsInteger: true, Bits: 16 or 32 }, Value.Type.IsInteger: true,
      Op: IrCastOp.SExt or IrCastOp.ZExt or IrCastOp.Trunc } => true,
    _ => false,
  };

  private static void Rewrite(IrFunction function, Pipeline pipeline) {
    var (loop, start, next, store) = pipeline;
    var body = loop.Latch;
    var currentValue = store.Value;
    var currentPointer = store.Pointer;

    // Fill computes exactly the first iteration. Reuse the IR cloner so every operand of
    // the copied address/value graph is remapped, including shared subexpressions.
    var seed = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance) { [loop.Counter] = start };
    var blocks = IrCloner.Clone(function, [body], seed, "pipeline.fill.", out var values);
    var fill = blocks[body];
    ((IrInstruction)values[store]).EraseFromParent();
    ((IrInstruction)values[next]).EraseFromParent();
    ((IrBr)loop.Preheader.Terminator!).Target = fill;

    var counter = loop.Counter;
    counter.RemoveIncoming(loop.Preheader);
    counter.AddIncoming(new IrConstantInt(counter.Type, start.Value + 1), fill);
    var pendingValue = loop.Header.AppendPhi(new IrPhi(currentValue.Type));
    pendingValue.AddIncoming(values.GetValueOrDefault(currentValue, currentValue), fill);
    pendingValue.AddIncoming(currentValue, body);
    var pendingPointer = loop.Header.AppendPhi(new IrPhi(currentPointer.Type));
    pendingPointer.AddIncoming(values.GetValueOrDefault(currentPointer, currentPointer), fill);
    // The legality proof establishes a two-byte positive stride. Advance the carried
    // destination directly rather than keeping a second, current-iteration address live.
    var nextPointer = body.InsertBefore(new IrGep(pendingPointer, new IrConstantInt(IrType.I16, 2)), next);
    pendingPointer.AddIncoming(nextPointer, body);

    // The previous iteration's store is independent of every current load. Place it
    // between the last load and the current computation to expose actual latency hiding.
    store.SetOperand(0, pendingValue);
    store.SetOperand(1, pendingPointer);
    var lastLoad = body.Instructions.OfType<IrLoad>().Last();
    var afterLoad = body.Instructions.SkipWhile(i => !ReferenceEquals(i, lastLoad)).Skip(1).First();
    if (!ReferenceEquals(afterLoad, store)) {
      body.Remove(store);
      body.InsertBefore(store, afterLoad);
    }

    // The original counter and comparison still terminate at precisely the scalar exit value.
    var drain = function.CreateBlock("pipeline.drain." + loop.Header.Label);
    drain.Append(new IrStore(pendingValue, pendingPointer));
    drain.Append(new IrBr(loop.Exit));
    ((IrCondBr)loop.Header.Terminator!).IfFalse = drain;
    foreach (var phi in loop.Exit.Phis)
      phi.RenameIncomingBlock(loop.Header, drain);
  }
}
