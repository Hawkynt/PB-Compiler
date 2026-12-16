using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0336 — native word-at-a-time classification of independent, bounded byte lanes.</summary>
public static class FsmPackedClassification {

  private const int _MIN_TRIPS = 16;

  private sealed record Classification(IrCmp Compare, IrLoad Input, int Threshold, bool Invert);

  private sealed record Loop(IrBasicBlock Body, IrBinary Next, IrStore Store, IrGep Source,
    Classification Class);

  /// <summary>Compiles profitable, provably independent byte-classification loops; returns their count.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.HasErrorHandler || fn.HasInlineAsm || fn.IsDeclaration)
      return 0;
    var addressed = fn.AddressTakenBlocks();
    var escape = new IrPointerEscapeAnalysis();
    var changed = 0;
    foreach (var header in fn.Blocks)
      if (Match(fn, header, addressed, escape) is { } loop) {
        Rewrite(loop);
        ++changed;
      }
    return changed;
  }

  private static Loop? Match(IrFunction fn, IrBasicBlock header, HashSet<IrBasicBlock> addressed,
      IrPointerEscapeAnalysis escape) {
    if (header.IsSourceEmptyLoopHeader || addressed.Contains(header)
        || header.Instructions is not [IrPhi counter, IrCmp test, IrCondBr branch]
        || !Equals(counter.Type, IrType.I16) || !ReferenceEquals(test.Lhs, counter)
        || !ReferenceEquals(branch.Condition, test) || test.Pred != IrCmpPred.Slt
        || test.Rhs is not IrConstantInt { Value: >= _MIN_TRIPS and <= short.MaxValue } limit
        || (limit.Value & 1) != 0)
      return null;

    var body = branch.IfTrue;
    if (ReferenceEquals(body, header) || ReferenceEquals(body, branch.IfFalse)
        || addressed.Contains(body) || body.Predecessors.ToList() is not [var bodyPred]
        || !ReferenceEquals(bodyPred, header)
        || body.Terminator is not IrBr back || !ReferenceEquals(back.Target, header)
        || header.Predecessors.Count() != 2 || counter.IncomingBlocks.Count != 2)
      return null;
    var pre = header.Predecessors.SingleOrDefault(block => !ReferenceEquals(block, body));
    if (pre?.Terminator is not IrBr
        || counter.IncomingFrom(pre) is not IrConstantInt { Value: 0 }
        || counter.IncomingFrom(body) is not IrBinary { Op: IrBinaryOp.Add, Rhs: IrConstantInt { Value: 1 } } next
        || !ReferenceEquals(next.Lhs, counter) || !ReferenceEquals(next.Parent, body)
        || next.Users.Any(user => !ReferenceEquals(user, counter)))
      return null;

    return MatchBody(fn, body, counter, next, back, limit.Value, escape);
  }

  private static Loop? MatchBody(IrFunction fn, IrBasicBlock body, IrPhi counter, IrBinary next, IrBr back,
      long trips, IrPointerEscapeAnalysis escape) {
    if (body.Instructions.OfType<IrStore>().ToList() is not [IrStore store]
        || store.IsPackedPrivateWrite || store.IsPackedMode13Write
        || store.Value is not IrInstruction result || Classify(result) is not { } classification
        || classification.Input.IsDeviceRead
        || classification.Input.Pointer is not IrGep source || store.Pointer is not IrGep destination
        || !IsBoundedArray(fn, source, counter, trips, escape)
        || !IsBoundedArray(fn, destination, counter, trips, escape)
        || ReferenceEquals(source.BasePtr, destination.BasePtr))
      return null;

    // Exactly the scalar work that will be replaced; no extra observation or escaping SSA value.
    var expected = new HashSet<IrInstruction> {
      source, classification.Input, classification.Compare, result, destination, store, next, back,
    };
    if (expected.Count != 8 || body.Instructions.Count != expected.Count
        || body.Instructions.Any(instruction => !expected.Contains(instruction))
        || expected.Any(instruction => !ReferenceEquals(instruction, next)
          && instruction.Users.Any(user => !ReferenceEquals(user.Parent, body))))
      return null;
    return new Loop(body, next, store, source, classification);
  }

  private static bool IsBoundedArray(IrFunction fn, IrGep address, IrPhi counter, long trips,
      IrPointerEscapeAnalysis escape)
    => ReferenceEquals(address.ByteOffset, counter)
      && (address.ElementType is null or { IsInteger: true, Bits: 8 })
      && address.BasePtr is IrAlloca { Allocated: { IsInteger: true, Bits: 8 } } allocation
      && ReferenceEquals(allocation.Parent, fn.Entry)
      && allocation.Count >= trips && escape.DoesNotEscape(allocation);

  private static Classification? Classify(IrInstruction result) {
    if (result.Type is not { IsInteger: true, Bits: 8 })
      return null;
    IrCmp? compare;
    var invert = false;
    switch (result) {
      case IrCast { Op: IrCastOp.ZExt, Value: IrCmp condition }:
        compare = condition;
        break;
      case IrSelect { Condition: IrCmp condition, IfTrue: IrConstantInt yes, IfFalse: IrConstantInt no }
        when (yes.Value, no.Value) is (0, 1) or (1, 0):
        compare = condition;
        invert = yes.Value == 0;
        break;
      default:
        return null;
    }
    if (compare.Lhs is not IrLoad { Type: { IsInteger: true, Bits: 8 } } input
        || compare.Rhs is not IrConstantInt constant)
      return null;
    var pattern = unchecked((byte)constant.Value);
    var threshold = compare.Pred switch {
      IrCmpPred.Uge or IrCmpPred.Ult => pattern,
      IrCmpPred.Ugt or IrCmpPred.Ule => pattern + 1,
      IrCmpPred.Slt or IrCmpPred.Sge when pattern == 0 => 128,
      _ => 0,
    };
    if (threshold is <= 0 or >= 256)
      return null;
    invert ^= compare.Pred is IrCmpPred.Ult or IrCmpPred.Ule or IrCmpPred.Sge;
    return new Classification(compare, input, threshold, invert);
  }

  private static void Rewrite(Loop loop) {
    var body = loop.Body;
    var store = loop.Store;
    var classification = loop.Class;
    var packed = body.InsertBefore(new IrLoad(IrType.U16, loop.Source), store);
    IrValue Binary(IrBinaryOp op, IrValue left, IrValue right)
      => body.InsertBefore(new IrBinary(op, left, right), store);
    IrConstantInt Constant(int value) => new(IrType.U16, value);

    IrValue bits = packed;
    if (classification.Threshold != 128) {
      var low = Binary(IrBinaryOp.And, packed, Constant(0x7f7f));
      var bias = classification.Threshold < 128 ? 128 - classification.Threshold : 256 - classification.Threshold;
      var sum = Binary(IrBinaryOp.Add, low, Constant(bias * 0x0101));
      // The low seven bits plus bias never exceed 254, so no addition carries into another lane.
      bits = Binary(classification.Threshold < 128 ? IrBinaryOp.Or : IrBinaryOp.And, sum, packed);
    }
    var high = Binary(IrBinaryOp.And, bits, Constant(0x8080));
    var answer = Binary(IrBinaryOp.LShr, high, Constant(7));
    if (classification.Invert)
      answer = Binary(IrBinaryOp.Xor, answer, Constant(0x0101));
    body.InsertBefore(new IrStore(answer, store.Pointer) { IsPackedPrivateWrite = true }, store);
    var originalResult = (IrInstruction)store.Value;
    store.EraseFromParent();
    originalResult.EraseFromParent();
    classification.Compare.EraseFromParent();
    classification.Input.EraseFromParent();
    loop.Next.SetOperand(1, new IrConstantInt(loop.Next.Type, 2));
  }
}
