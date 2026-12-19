namespace PowerBasic.Compiler.Ir.Passes;

public static partial class StringAllocationElimination {

  private const string _FROM_FIXED = "rt_str_from_fixed";
  private const string _VAL_MEM = "rt_val_mem";

  /// <summary>
  /// O0286 — <c>READ</c> of a numeric item copies the item's bytes out of the DATA pool into a fresh
  /// string only for <c>rt_str_val</c> to parse and free it. On the DOS runtime the parse can read the
  /// pool directly (<c>rt_val_mem</c>), so the copy, its heap block and its release disappear.
  /// Returns the number of copies removed.
  /// </summary>
  /// <remarks>
  /// Native x86-16 only: the entry exists in the DOS runtime alone. The copy's sole user must be the
  /// parse, in the same block and after it; nothing between them may call anything or store anywhere
  /// but to a different global or a frame slot, so the bytes read later are the bytes the copy would
  /// have taken. The source must address a defined global's own storage, never the string heap.
  /// An over-long item still raises "String too long" through the original copy inside rt_val_mem.
  /// As for every O0286 rewrite, the removed allocation cannot report "Out of string space" any more;
  /// functions with an error handler are left alone, so no handler can observe that difference.
  /// </remarks>
  public static int RunDataValues(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var rewritten = 0;
    foreach (var function in module.Functions.ToList()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var parse in function.AllInstructions.OfType<IrCall>().ToList())
        if (TryParseInPlace(module, parse))
          ++rewritten;
    }
    return rewritten;
  }

  private static bool TryParseInPlace(IrModule module, IrCall parse) {
    if (parse.Parent is not { } block
        || parse.Callee is not IrFunction { Name: "rt_str_val", IsDeclaration: true }
        || parse.ArgCount != 1 || !parse.Type.Equals(IrType.F64)
        || parse.GetOperand(1) is not IrCall { Callee: IrFunction { Name: _FROM_FIXED, IsDeclaration: true } } copy
        || copy.ArgCount != 2 || !copy.Type.Equals(IrType.Ptr)
        || !ReferenceEquals(copy.Parent, block) || copy.Users.Count != 1
        || copy.GetOperand(1) is not { } source || !source.Type.Equals(IrType.Ptr)
        || copy.GetOperand(2) is not { } length || !length.Type.Equals(IrType.I32)
        || GlobalRoot(source) is not { } pool
        || !OnlyUnrelatedWorkBetween(block, copy, parse, pool)
        || ValueInPlace(module) is not { } entry)
      return false;

    var value = block.InsertBefore(new IrCall(IrType.F64, entry, [source, length]), parse);
    parse.ReplaceAllUsesWith(value);
    parse.EraseFromParent();
    copy.EraseFromParent();
    return true;
  }

  /// <summary>The defined global a pointer addresses through constant-or-dynamic GEPs; null otherwise.</summary>
  private static IrGlobalVariable? GlobalRoot(IrValue pointer) {
    for (var depth = 0; depth < 16; ++depth)
      switch (pointer) {
        case IrGlobalVariable global:
          return global;
        case IrGep gep when gep.BasePtr.Type.Equals(IrType.Ptr):
          pointer = gep.BasePtr;
          break;
        default:
          return null;
      }
    return null;
  }

  /// <summary>
  /// Whether every instruction strictly between the copy and the parse leaves the source bytes alone
  /// and cannot fail: only non-trapping computation, loads, and stores into another global or a frame slot.
  /// </summary>
  private static bool OnlyUnrelatedWorkBetween(IrBasicBlock block, IrCall copy, IrCall parse, IrGlobalVariable pool) {
    var inside = false;
    foreach (var instruction in block.Instructions) {
      if (ReferenceEquals(instruction, copy)) {
        inside = true;
        continue;
      }
      if (ReferenceEquals(instruction, parse))
        return inside;
      if (!inside)
        continue;
      var leavesSourceAlone = instruction switch {
        // a division could raise its error ahead of the copy's "String too long" that now moves past it
        IrBinary { Op: IrBinaryOp.SDiv or IrBinaryOp.UDiv or IrBinaryOp.SRem or IrBinaryOp.URem or IrBinaryOp.FDiv } => false,
        IrBinary or IrCmp or IrCast or IrFNeg or IrGep or IrFarPtr or IrLoad or IrSelect => true,
        IrStore store => store.Pointer is IrAlloca
          || store.Pointer is IrGlobalVariable other && !ReferenceEquals(other, pool),
        _ => false,                                   // a call, inline assembly or anything unforeseen
      };
      if (!leavesSourceAlone)
        return false;
    }
    return false;
  }

  /// <summary>The <c>rt_val_mem(ptr, i32) -> f64</c> declaration; null if the name is taken by another shape.</summary>
  private static IrFunction? ValueInPlace(IrModule module) {
    if (module.FindFunction(_VAL_MEM) is not { } existing)
      return module.AddFunction(new IrFunction(_VAL_MEM, IrType.F64,
        [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    return existing.IsDeclaration && existing.ReturnType.Equals(IrType.F64)
      && existing.Parameters.Select(parameter => parameter.Type).SequenceEqual([IrType.Ptr, IrType.I32])
      ? existing : null;
  }
}
