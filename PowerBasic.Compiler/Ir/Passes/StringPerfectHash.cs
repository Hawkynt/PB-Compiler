namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0335 — chooses one collision-free feature of a literal string set, then verifies the whole string.</summary>
internal static class StringPerfectHash {

  private const int _MIN_KEYS = 4;
  private const int _MAX_KEYS = 256;
  private const int _MAX_POSITION = 32;

  private sealed record Arm(IrBasicBlock Block, IrCondBr Branch, IrValue Handle, IrCall Copy,
    byte[] Bytes, IrBasicBlock Hit, IrBasicBlock Miss);
  private sealed record Feature(int Position, DataPerfectHash Hash, long[] Values);

  public static int Run(IrModule module) {
    var changed = 0;
    foreach (var function in module.Functions.ToList()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var first in function.Blocks.ToList())
        if (TryChain(function, first, out var arms, out var predecessor)
            && ChooseFeature(arms) is { } feature) {
          Rewrite(module, function, arms, predecessor, feature);
          ++changed;
        }
    }
    return changed;
  }

  private static bool TryChain(IrFunction function, IrBasicBlock first, out List<Arm> arms,
      out IrBasicBlock? predecessor) {
    arms = [];
    predecessor = null;
    if (!ReferenceEquals(function.Entry, first)) {
      if (first.Predecessors.ToArray() is not [var before] || before.Terminator is not IrBr)
        return false;
      predecessor = before;
    }

    var current = first;
    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    while (arms.Count < _MAX_KEYS && seen.Add(current) && Match(current) is { } arm) {
      if (arms.Count == 0) {
        if (arm.Handle is not IrArgument && !(predecessor is not null
            && arm.Handle is IrInstruction instruction && ReferenceEquals(instruction.Parent, predecessor)))
          return false;
      } else if (!ReferenceEquals(arm.Handle, arms[0].Handle))
        break;

      arms.Add(arm);
      if (arm.Miss.Predecessors.ToArray() is not [var previous] || !ReferenceEquals(previous, current))
        break;
      current = arm.Miss;
    }

    if (arms.Count < _MIN_KEYS)
      return false;
    var fallback = arms[^1].Miss;
    return !arms.Any(arm => ReferenceEquals(arm.Block, fallback)) && !fallback.Phis.Any()
      && arms.All(arm => arms.All(other => !ReferenceEquals(other.Block, arm.Hit)));
  }

  private static Arm? Match(IrBasicBlock block) {
    if (block.Instructions.Count != 5
        || block.Terminator is not IrCondBr { Condition: IrCmp { Pred: IrCmpPred.Eq or IrCmpPred.Ne } test } branch)
      return null;
    var answerValue = test.Lhs is IrConstantInt { IsZero: true } ? test.Rhs
      : test.Rhs is IrConstantInt { IsZero: true } ? test.Lhs : null;
    if (answerValue is not IrCall { Callee: IrFunction { Name: "rt_str_compare" or "rt_str_compare_eq",
          IsDeclaration: true }, ArgCount: 2, Users.Count: 1 } answer
        || !ReferenceEquals(answer.Parent, block) || test.Users.Count != 1)
      return null;

    for (var side = 1; side <= 2; ++side) {
      if (answer.GetOperand(side) is not IrCall { Callee: IrFunction { Name: "rt_str_dup", IsDeclaration: true },
            ArgCount: 1, Users.Count: 1 } copy
          || answer.GetOperand(3 - side) is not IrCall { Callee: IrFunction { Name: "rt_str_const",
            IsDeclaration: true }, ArgCount: 2, Users.Count: 1 } literal
          || !ReferenceEquals(copy.Parent, block) || !ReferenceEquals(literal.Parent, block)
          || literal.GetOperand(1) is not IrGlobalVariable { Bytes: { Length: > 0 } bytes } global
          || literal.GetOperand(2) is not IrConstantInt length || length.Value != bytes.Length
          || !global.Users.All(user => user is IrCall { Callee: IrFunction { Name: "rt_str_const",
            IsDeclaration: true }, ArgCount: 2 } call && ReferenceEquals(call.GetOperand(1), global)))
        continue;

      var hit = test.Pred == IrCmpPred.Eq ? branch.IfTrue : branch.IfFalse;
      var miss = test.Pred == IrCmpPred.Eq ? branch.IfFalse : branch.IfTrue;
      return new(block, branch, copy.GetOperand(1), copy, bytes, hit, miss);
    }
    return null;
  }

  private static Feature? ChooseFeature(List<Arm> arms) {
    var lengths = arms.Select(arm => (long)arm.Bytes.Length).ToArray();
    if (lengths.All(length => length <= short.MaxValue)
        && DataPerfectHash.TryCreate(lengths, 16, isStringFeature: true) is { } lengthHash)
      return new(-1, lengthHash, lengths);

    var common = Math.Min(_MAX_POSITION, arms.Min(arm => arm.Bytes.Length));
    for (var position = 0; position < common; ++position) {
      var values = arms.Select(arm => (long)arm.Bytes[position]).ToArray();
      if (DataPerfectHash.TryCreate(values, 8, isStringFeature: true) is { } hash)
        return new(position, hash, values);
    }
    return null;
  }

  private static void Rewrite(IrModule module, IrFunction function, List<Arm> arms,
      IrBasicBlock? predecessor, Feature feature) {
    var block = predecessor ?? function.CreateEntryBlock($"strhash.{function.Blocks.Count}");
    block.Terminator?.EraseFromParent();
    var handle = arms[0].Handle;
    IrValue observed;
    if (feature.Position < 0) {
      var length = module.FindFunction("rt_str_len_borrow")
        ?? module.AddFunction(new IrFunction("rt_str_len_borrow", IrType.I32, [new IrArgument(IrType.Ptr, 0)]));
      observed = block.Append(new IrCall(IrType.I32, length, [handle]));
    } else {
      var copy = block.Append(new IrCall(IrType.Ptr, arms[0].Copy.Callee, [handle], arms[0].Copy.Convention));
      var charAt = module.FindFunction("rt_str_char_at")
        ?? module.AddFunction(new IrFunction("rt_str_char_at", IrType.I32,
          [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
      observed = block.Append(new IrCall(IrType.I32, charAt,
        [copy, new IrConstantInt(IrType.I32, feature.Position + 1)]));
    }

    IrValue subject = block.Append(new IrCast(IrCastOp.Trunc, observed, IrType.U16));
    if (feature.Hash.Shift != 0)
      subject = block.Append(new IrBinary(IrBinaryOp.LShr, subject,
        new IrConstantInt(IrType.U16, feature.Hash.Shift)));
    var mask = feature.Hash.Indices.Length - 1;
    subject = block.Append(new IrBinary(IrBinaryOp.And, subject, new IrConstantInt(IrType.U16, mask)));
    var fallback = arms[^1].Miss;
    var dispatch = new IrSwitch(subject, fallback);
    for (var i = 0; i < arms.Count; ++i) {
      var arm = arms[i];
      dispatch.AddCase((feature.Values[i] >> feature.Hash.Shift) & mask, arm.Block);
      // The discriminator is perfect only on members. Retain the original consuming comparison.
      if (ReferenceEquals(arm.Branch.IfTrue, arm.Miss))
        arm.Branch.IfTrue = fallback;
      else
        arm.Branch.IfFalse = fallback;
    }
    block.Append(dispatch);
  }
}
