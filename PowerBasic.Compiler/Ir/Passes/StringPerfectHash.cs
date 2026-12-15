namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0335 — chooses a collision-free feature hash of a literal string set, then verifies the whole string.</summary>
internal static class StringPerfectHash {

  private const int _MIN_KEYS = 4;
  private const int _MAX_KEYS = 256;
  private const int _MAX_POSITION = 32;
  private const int _MAX_PAIR_POSITION = 8;

  private sealed record Arm(IrBasicBlock Block, IrCondBr Branch, IrValue Handle, IrCall Copy,
    byte[] Bytes, IrBasicBlock Hit, IrBasicBlock Miss, IrLoad? Reload, IrInstruction[] Suffix);
  private sealed record Feature(int Position, DataPerfectHash Hash, long[] Values, int? Second = null, int MixShift = 0);

  public static int Run(IrModule module) {
    var changed = 0;
    foreach (var function in module.Functions.ToList()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var first in function.Blocks.ToList())
        if (TryChain(first, out var arms)
            && ChooseFeature(arms) is { } feature) {
          Rewrite(module, function, arms, feature);
          ++changed;
        }
    }
    return changed;
  }

  private static bool TryChain(IrBasicBlock first, out List<Arm> arms) {
    arms = [];
    var current = first;
    var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    while (arms.Count < _MAX_KEYS && seen.Add(current) && Match(current, arms.Count == 0) is { } arm) {
      if (arms.Count > 0 && !SameSource(arms[0], arm))
        break;
      arms.Add(arm);
      if (arm.Miss.Predecessors.ToArray() is not [var previous] || !ReferenceEquals(previous, current))
        break;
      current = arm.Miss;
    }

    if (arms.Count < _MIN_KEYS)
      return false;
    var fallback = arms[^1].Miss;
    var blocks = arms.Select(arm => arm.Block).ToHashSet(ReferenceEqualityComparer.Instance);
    return !blocks.Contains(fallback) && !fallback.Phis.Any()
      && arms.All(arm => !blocks.Contains(arm.Hit));
  }

  private static bool SameSource(Arm first, Arm next)
    => first.Reload is { } load
      ? next.Reload is { } other && ReferenceEquals(load.Pointer, other.Pointer)
      : next.Reload is null && ReferenceEquals(first.Handle, next.Handle);

  private static Arm? Match(IrBasicBlock block, bool allowPrefix) {
    if (block.Instructions.Count < 5
        || block.Terminator is not IrCondBr { Condition: IrCmp { Pred: IrCmpPred.Eq or IrCmpPred.Ne } test } branch)
      return null;
    var answerValue = test.Lhs is IrConstantInt { IsZero: true } ? test.Rhs
      : test.Rhs is IrConstantInt { IsZero: true } ? test.Lhs : null;
    if (answerValue is not IrCall { Callee: IrFunction { Name: "rt_str_compare" or "rt_str_compare_eq",
          IsDeclaration: true }, ArgCount: 2, Users.Count: 1 } answer
        || !ReferenceEquals(answer.Parent, block) || !ReferenceEquals(test.Parent, block) || test.Users.Count != 1)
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

      var handle = copy.GetOperand(1);
      var reload = handle is IrLoad { IsDeviceRead: false, Users.Count: 1 } load
        && ReferenceEquals(load.Parent, block) && IsOrdinaryCell(load.Pointer) ? load : null;
      IrInstruction[] suffix = reload is null
        ? [copy, literal, answer, test, branch]
        : [reload, copy, literal, answer, test, branch];
      if (!block.Instructions.TakeLast(suffix.Length).ToHashSet(ReferenceEqualityComparer.Instance).SetEquals(suffix)
          || !allowPrefix && block.Instructions.Count != suffix.Length)
        continue;

      var hit = test.Pred == IrCmpPred.Eq ? branch.IfTrue : branch.IfFalse;
      var miss = test.Pred == IrCmpPred.Eq ? branch.IfFalse : branch.IfTrue;
      return new(block, branch, handle, copy, bytes, hit, miss, reload, suffix);
    }
    return null;
  }

  private static bool IsOrdinaryCell(IrValue pointer) => pointer switch {
    IrAlloca slot => slot.Allocated.IsPointer,
    IrGlobalVariable global => global.ValueType.IsPointer,
    _ => false,
  };

  private static Feature? ChooseFeature(List<Arm> arms) {
    var lengths = arms.Select(arm => (long)arm.Bytes.Length).ToArray();
    var lengthFits = lengths.All(length => length <= short.MaxValue);
    if (lengthFits && DataPerfectHash.TryCreate(lengths, 16, isStringFeature: true) is { } lengthHash)
      return new(-1, lengthHash, lengths);

    // The runtime character read returns zero past the end, so short keys do not
    // prevent using a later position to discriminate longer keys.
    var positions = Math.Min(_MAX_POSITION, arms.Max(arm => arm.Bytes.Length));
    var columns = new long[positions][];
    for (var position = 0; position < positions; ++position) {
      var values = columns[position] = arms.Select(arm => position < arm.Bytes.Length ? (long)arm.Bytes[position] : 0)
        .ToArray();
      if (DataPerfectHash.TryCreate(values, 8, isStringFeature: true) is { } hash)
        return new(position, hash, values);
    }

    var pairLimit = Math.Min(positions, _MAX_PAIR_POSITION);
    for (var right = 0; right < pairLimit; ++right)
      if (lengthFits && Mix(-1, lengths, right, columns[right]) is { } lengthPair)
        return lengthPair;
    if (arms.Count < 8)
      return null;
    for (var left = 0; left < pairLimit; ++left)
      for (var right = 0; right < pairLimit; ++right)
        if (left != right && Mix(left, columns[left], right, columns[right]) is { } pair)
          return pair;
    return null;
  }

  private static Feature? Mix(int left, long[] first, int right, long[] second) {
    for (var shift = 1; shift <= 7; ++shift) {
      var values = new long[first.Length];
      for (var i = 0; i < values.Length; ++i)
        values[i] = (first[i] ^ (second[i] << shift)) & 0xffff;
      if (DataPerfectHash.TryCreate(values, 16, isStringFeature: true) is { } hash)
        return new(left, hash, values, right, shift);
    }
    return null;
  }

  private static void Rewrite(IrModule module, IrFunction function, List<Arm> arms,
      Feature feature) {
    var first = arms[0];
    var block = first.Block;
    var verification = function.CreateBlock($"strhash.verify.{function.Blocks.Count}");
    foreach (var instruction in block.Instructions.TakeLast(first.Suffix.Length).ToArray()) {
      block.Remove(instruction);
      verification.Append(instruction);
    }
    foreach (var phi in first.Hit.Phis)
      phi.RenameIncomingBlock(block, verification);
    arms[0] = first with { Block = verification };
    var handle = first.Reload is { } load
      ? block.Append(new IrLoad(load.Type, load.Pointer)) : first.Handle;
    IrValue subject = Observe(module, block, first, handle, feature.Position);
    if (feature.Second is { } second) {
      var other = Observe(module, block, first, handle, second);
      var shifted = block.Append(new IrBinary(IrBinaryOp.Shl, other,
        new IrConstantInt(IrType.U16, feature.MixShift)));
      subject = block.Append(new IrBinary(IrBinaryOp.Xor, subject, shifted));
    }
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

  private static IrValue Observe(IrModule module, IrBasicBlock block, Arm arm, IrValue handle, int position) {
    IrValue observed;
    if (position < 0) {
      var length = module.FindFunction("rt_str_len_borrow")
        ?? module.AddFunction(new IrFunction("rt_str_len_borrow", IrType.I32, [new IrArgument(IrType.Ptr, 0)]));
      observed = block.Append(new IrCall(IrType.I32, length, [handle]));
    } else {
      var copy = block.Append(new IrCall(IrType.Ptr, arm.Copy.Callee, [handle], arm.Copy.Convention));
      var charAt = module.FindFunction("rt_str_char_at")
        ?? module.AddFunction(new IrFunction("rt_str_char_at", IrType.I32,
          [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
      observed = block.Append(new IrCall(IrType.I32, charAt,
        [copy, new IrConstantInt(IrType.I32, position + 1)]));
    }
    return block.Append(new IrCast(IrCastOp.Trunc, observed, IrType.U16));
  }
}
