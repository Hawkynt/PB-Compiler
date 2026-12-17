namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0179 — removes the complete ownership round trip for a string assigned to itself, or both
/// owned temporaries of a comparison of the same stable cell. Runs before SSA promotion loses
/// the identity of the source and destination storage.
/// </summary>
public static class StringSelfAssignment {

  /// <summary>Elides proven self-assignments and self-comparisons; returns the number rewritten.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.Entry is null || fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changed = 0;
    foreach (var block in fn.Blocks)
      for (var index = 0; index < block.Instructions.Count;)
        if (TryElide(block.Instructions, index))
          ++changed;
        else
          ++index;

    return changed;
  }

  private static bool TryElide(IReadOnlyList<IrInstruction> instructions, int index) {
    if (index + 2 >= instructions.Count
        || instructions[index] is not IrLoad { IsDeviceRead: false } read
        || !read.Type.IsPointer
        || read.Pointer is not (IrAlloca or IrArgument or IrGlobalVariable)
        || instructions[index + 1] is not IrCall copy
        || !IsUnaryUse(read, copy, "rt_str_dup"))
      return false;

    // Shared storage can have just a duplicate/store, without a lowered release.
    if (instructions[index + 2] is IrStore store && IsSelfStore(store, copy, read.Pointer)) {
      Erase(store, copy, read);
      return true;
    }

    if (index + 4 >= instructions.Count
        || instructions[index + 2] is not IrLoad { IsDeviceRead: false } second
        || !second.Type.IsPointer
        || !ReferenceEquals(second.Pointer, read.Pointer)
        || instructions[index + 3] is not IrCall consume)
      return false;

    // The local/BYREF assignment frees the original cell's handle before replacing it.
    if (IsUnaryUse(second, consume, "rt_str_free")
        && consume.HasNoUsers
        && instructions[index + 4] is IrStore replacement
        && IsSelfStore(replacement, copy, read.Pointer)) {
      Erase(replacement, consume, second, copy, read);
      return true;
    }

    // Both reads are of the same cell, and the intervening duplicate does not modify that cell.
    // The three-way comparison consumes both temporary copies and necessarily returns zero.
    if (!IsUnaryUse(second, consume, "rt_str_dup")
        || instructions[index + 4] is not IrCall { Callee: IrFunction { Name: "rt_str_compare" },
          ArgCount: 2 } compare
        || !ReferenceEquals(compare.GetOperand(1), copy)
        || !ReferenceEquals(compare.GetOperand(2), consume)
        || !IsOnlyUser(copy, compare)
        || !IsOnlyUser(consume, compare))
      return false;

    compare.ReplaceAllUsesWith(new IrConstantInt(compare.Type, 0));
    Erase(compare, consume, second, copy, read);
    return true;
  }

  private static bool IsSelfStore(IrStore store, IrCall copy, IrValue slot)
    => ReferenceEquals(store.Pointer, slot) && ReferenceEquals(store.Value, copy) && IsOnlyUser(copy, store);

  private static bool IsUnaryUse(IrValue value, IrCall call, string name)
    => call.Callee is IrFunction callee && callee.Name == name && call.ArgCount == 1
       && ReferenceEquals(call.GetOperand(1), value) && IsOnlyUser(value, call);

  private static bool IsOnlyUser(IrValue value, IrInstruction user)
    => value.Users.Count == 1 && ReferenceEquals(value.Users[0], user);

  // Remove consumers before producers so the intrusive use lists stay exact.
  private static void Erase(params IrInstruction[] instructions) {
    foreach (var instruction in instructions)
      instruction.EraseFromParent();
  }
}
