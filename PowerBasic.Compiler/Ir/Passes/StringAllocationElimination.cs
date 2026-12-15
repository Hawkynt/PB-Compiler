using System.Diagnostics;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Eliminates single-use string allocations whose contents need not be materialized.
///
/// <para>
/// O0286 is the general allocation-elimination idea, but the IR does not need general escape
/// analysis for this useful string case: a substring with exactly one user, <c>rt_str_len</c>, is
/// already proven not to escape. LEFT$/RIGHT$/MID$ determine their result length entirely from the
/// source length and their integer arguments, so materializing the bytes is wasted work.
/// </para>
///
/// <para>
/// The replacement <c>rt_str_len(source)</c> is deliberately inserted where the substring call used
/// to execute, rather than where its outer LEN executes. The substring routines consume their owned
/// source handle; keeping that consumption at the original program point preserves call ordering and
/// temporary lifetime even when the SSA value is carried into another block.
/// </para>
/// </summary>
public static class StringAllocationElimination {

  private const string _LEN = "rt_str_len";
  private const string _LEFT = "rt_str_left";
  private const string _RIGHT = "rt_str_right";
  private const string _MID = "rt_str_mid";
  private const string _MID2 = "rt_str_mid2";

  /// <summary>Replaces length-only substring temporaries with scalar length arithmetic; the number removed.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);

    var rewritten = 0;
    int sweep;
    do {
      sweep = 0;
      foreach (var function in module.Functions.ToList()) {
        if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
          continue;

        foreach (var consumer in function.AllInstructions.OfType<IrCall>().ToList())
          if (TryEliminateFreshTree(consumer))
            ++sweep;

        foreach (var length in function.AllInstructions.OfType<IrCall>().ToList()) {
          if (length.Parent is null || length.Callee is not IrFunction { Name: _LEN } || length.ArgCount != 1)
            continue;
          if (length.GetOperand(1) is not IrCall { Parent: not null, Callee: IrFunction sliceCallee } slice
              || slice.Users.Count != 1)
            continue;

          var expectedArgs = sliceCallee.Name switch {
            _LEFT or _RIGHT => 2,
            _MID => 3,
            _MID2 => 2,
            _ => 0,
          };
          if (expectedArgs == 0 || slice.ArgCount != expectedArgs)
            continue;

          var block = slice.Parent!;
          var source = slice.GetOperand(1);
          var sourceLength = block.InsertBefore(new IrCall(length.Type, length.Callee, [source]), slice);
          var replacement = sliceCallee.Name switch {
            _LEFT or _RIGHT => ClampCount(block, slice, slice.GetOperand(2), sourceLength),
            _MID => MidLength(block, slice, sourceLength, slice.GetOperand(2), slice.GetOperand(3)),
            _MID2 => MidToEndLength(block, slice, sourceLength, slice.GetOperand(2)),
            _ => throw new UnreachableException(),
          };

          length.ReplaceAllUsesWith(replacement);
          length.EraseFromParent();
          slice.EraseFromParent();
          ++sweep;
        }
      }
      rewritten += sweep;
    } while (sweep != 0);

    return rewritten;
  }


  // A bounded tree proves both non-escape (one ownership use per node) and the absence of a
  // byte observer. Restrict its lifetime to one block with no intervening heap observations.
  private const int _MAX_PROVEN_LENGTH = 255;

  private static bool TryEliminateFreshTree(IrCall consumer) {
    if (consumer.Parent is not { } block || consumer.Callee is not IrFunction { IsDeclaration: true } observer
        || consumer.ArgCount != 1)
      return false;
    var name = observer.Name;
    if (name is not (_LEN or "rt_str_asc" or "rt_str_free"))
      return false;
    if (name == "rt_str_free" ? consumer.Type != IrType.Void : consumer.Type != IrType.I32)
      return false;
    if (consumer.GetOperand(1) is not IrCall root)
      return false;

    var producers = new List<IrCall>();
    if (!TryDescribe(root, block, producers, 0, out var length) || !IsUnobserved(block, consumer, producers))
      return false;

    if (name == "rt_str_asc") {
      // ASC of an empty string is target dependent, but CHR always contains exactly one byte.
      if (root.Callee is not IrFunction { Name: "rt_str_chr" })
        return false;
      var code = root.GetOperand(1);
      var lowByte = block.InsertBefore(new IrBinary(IrBinaryOp.And, code, IrBuilder.ConstI32(255)), root);
      consumer.ReplaceAllUsesWith(lowByte);
    } else if (name == _LEN)
      consumer.ReplaceAllUsesWith(IrBuilder.ConstI32(length));

    consumer.EraseFromParent();
    for (var i = producers.Count - 1; i >= 0; --i)
      producers[i].EraseFromParent();
    return true;
  }

  private static bool TryDescribe(IrValue value, IrBasicBlock block, List<IrCall> producers, int depth,
      out int length) {
    length = 0;
    // Bound recursion even for adversarially deep expression trees.
    if (depth >= 64 || value is not IrCall { Callee: IrFunction { IsDeclaration: true } callee } call
        || !ReferenceEquals(call.Parent, block) || !call.Type.IsPointer || call.Users.Count != 1
        || producers.Contains(call))
      return false;

    switch (callee.Name) {
      case "rt_str_chr" when call.ArgCount == 1 && call.GetOperand(1).Type == IrType.I32:
        length = 1;
        break;
      case "rt_str_space" when call.ArgCount == 1:
      case "rt_str_string" when call.ArgCount == 2 && call.GetOperand(2).Type == IrType.I32:
        if (call.GetOperand(1) is not IrConstantInt { Type: var type, Value: >= 0 and <= _MAX_PROVEN_LENGTH } count
            || type != IrType.I32)
          return false;
        length = (int)count.Value;
        break;
      case "rt_str_ucase" or "rt_str_lcase" or "rt_str_ucase_ascii" or "rt_str_lcase_ascii"
        when call.ArgCount == 1:
        if (!TryDescribe(call.GetOperand(1), block, producers, depth + 1, out length))
          return false;
        break;
      case "rt_str_concat" when call.ArgCount == 2:
        if (!TryAddPieces(call, block, producers, depth, 1, out length))
          return false;
        break;
      case "rt_str_concat_n" when call.ArgCount >= 3
        && call.GetOperand(1) is IrConstantInt arity && arity.Value == call.ArgCount - 1:
        if (!TryAddPieces(call, block, producers, depth, 2, out length))
          return false;
        break;
      default:
        return false;
    }

    producers.Add(call);
    return true;
  }

  private static bool TryAddPieces(IrCall call, IrBasicBlock block, List<IrCall> producers, int depth,
      int first, out int length) {
    length = 0;
    for (var i = first; i <= call.ArgCount; ++i) {
      if (!TryDescribe(call.GetOperand(i), block, producers, depth + 1, out var piece)
          || piece > _MAX_PROVEN_LENGTH - length)
        return false;
      length += piece;
    }
    return true;
  }

  private static bool IsUnobserved(IrBasicBlock block, IrCall consumer, List<IrCall> producers) {
    var remaining = new HashSet<IrCall>(producers, ReferenceEqualityComparer.Instance);
    var started = false;
    foreach (var instruction in block.Instructions) {
      if (ReferenceEquals(instruction, consumer))
        return remaining.Count == 0;
      if (instruction is IrCall call && remaining.Remove(call)) {
        started = true;
        continue;
      }
      if (started && instruction is not (IrCast or IrCmp or IrSelect))
        return false;
    }
    return false;
  }

  /// <summary>LEFT$/RIGHT$: min(max(count, 0), sourceLength).</summary>
  private static IrValue ClampCount(IrBasicBlock block, IrInstruction at, IrValue count, IrValue sourceLength) {
    var zero = new IrConstantInt(count.Type, 0);
    var negative = block.InsertBefore(new IrCmp(IrCmpPred.Slt, count, zero), at);
    var nonNegative = block.InsertBefore(new IrSelect(negative, zero, count), at);
    var pastEnd = block.InsertBefore(new IrCmp(IrCmpPred.Sgt, nonNegative, sourceLength), at);
    return block.InsertBefore(new IrSelect(pastEnd, sourceLength, nonNegative), at);
  }

  /// <summary>MID$(s,start): max(0, sourceLength - max(start,1) + 1).</summary>
  private static IrValue MidToEndLength(IrBasicBlock block, IrInstruction at, IrValue sourceLength, IrValue start) {
    var (clampedStart, pastEnd) = ClampStart(block, at, sourceLength, start);
    var one = new IrConstantInt(start.Type, 1);
    var remainingMinusOne = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, sourceLength, clampedStart), at);
    var remaining = block.InsertBefore(new IrBinary(IrBinaryOp.Add, remainingMinusOne, one), at);
    return block.InsertBefore(new IrSelect(pastEnd, new IrConstantInt(sourceLength.Type, 0), remaining), at);
  }

  /// <summary>MID$(s,start,count), including its start&lt;1, start&gt;LEN and count&lt;=0 rules.</summary>
  private static IrValue MidLength(IrBasicBlock block, IrInstruction at, IrValue sourceLength, IrValue start, IrValue count) {
    var (clampedStart, pastEnd) = ClampStart(block, at, sourceLength, start);
    var one = new IrConstantInt(start.Type, 1);
    var zero = new IrConstantInt(count.Type, 0);
    var remainingMinusOne = block.InsertBefore(new IrBinary(IrBinaryOp.Sub, sourceLength, clampedStart), at);
    var remaining = block.InsertBefore(new IrBinary(IrBinaryOp.Add, remainingMinusOne, one), at);
    var nonPositive = block.InsertBefore(new IrCmp(IrCmpPred.Sle, count, zero), at);
    var tooLong = block.InsertBefore(new IrCmp(IrCmpPred.Sgt, count, remaining), at);
    var bounded = block.InsertBefore(new IrSelect(tooLong, remaining, count), at);
    var positive = block.InsertBefore(new IrSelect(nonPositive, zero, bounded), at);
    return block.InsertBefore(new IrSelect(pastEnd, zero, positive), at);
  }

  private static (IrValue Start, IrValue PastEnd) ClampStart(
      IrBasicBlock block, IrInstruction at, IrValue sourceLength, IrValue start) {
    var one = new IrConstantInt(start.Type, 1);
    var beforeFirst = block.InsertBefore(new IrCmp(IrCmpPred.Slt, start, one), at);
    var clamped = block.InsertBefore(new IrSelect(beforeFirst, one, start), at);
    var pastEnd = block.InsertBefore(new IrCmp(IrCmpPred.Sgt, clamped, sourceLength), at);
    return (clamped, pastEnd);
  }
}
