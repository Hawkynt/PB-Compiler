namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Combines a closed DOS entry's literal console output into one ordinary length-delimited print.
/// The existing runtime retains ownership of the actual device write and program exit.
/// </summary>
public static class TrivialIoLowering {

  private const int _MAX_BYTES = 32750;

  /// <summary>Returns the number of output calls removed; declines without changing the module.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    if (!module.OwnsProcedureAbi || module.ProcedureLoweringDeclines.Count != 0
        || module.FindFunction("main") is not { HasErrorHandler: false, HasInlineAsm: false } main
        || !main.HasNoUsers || main.Parameters.Count != 0 || main.ReturnType != IrType.Void
        || main.Blocks.Count != 1 || module.Functions.Any(f => !f.IsDeclaration && f != main))
      return 0;

    var block = main.Blocks[0];
    var instructions = block.Instructions;
    var end = instructions.Count - 1;
    if (block.Terminator is IrUnreachable && end > 0
        && instructions[end - 1] is IrCall { Callee: IrFunction { Name: "rt_end", IsDeclaration: true } } exit
        && exit.ArgCount == 1 && exit.Args.Single() is IrConstantInt)
      --end;
    else if (block.Terminator is not IrRet { HasValue: false })
      return 0;

    if (end < 2)
      return 0;

    // Prove the entire body before adding a literal or altering even one instruction.
    var bytes = new List<byte>();
    var column = 0;
    for (var i = 0; i < end; ++i)
      if (instructions[i] is not IrCall { Callee: IrFunction { IsDeclaration: true } callee } call
          || call.Type != IrType.Void || !TryAppend(module, call, callee.Name, bytes, ref column))
        return 0;

    var print = module.FindFunction("rt_print_str");
    if (print is not null && (!print.IsDeclaration || print.ReturnType != IrType.Void
        || !print.Parameters.Select(p => p.Type).SequenceEqual([IrType.Ptr, IrType.I32])))
      return 0;
    print ??= module.AddFunction(new IrFunction("rt_print_str", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var literal = module.AddStringConstant(bytes.ToArray());
    var original = instructions.Take(end).ToArray();
    block.InsertBefore(new IrCall(IrType.Void, print,
      [literal, new IrConstantInt(IrType.I32, bytes.Count)], print.Convention), original[0]);
    foreach (var instruction in original)
      instruction.EraseFromParent();
    return original.Length - 1;
  }

  private static bool TryAppend(IrModule module, IrCall call, string name, List<byte> bytes, ref int column) {
    switch (name) {
      case "rt_print_str": {
        var args = call.Args.ToArray();
        if (args is not [IrGlobalVariable { Bytes: { } literal } global, IrConstantInt length]
            || !global.Name.StartsWith(".str", StringComparison.Ordinal) || !module.Globals.Contains(global)
            || length.Value != literal.Length || literal.Length > _MAX_BYTES - bytes.Count
            || literal.Any(b => b is < 0x20 or > 0x7e))
          return false;
        bytes.AddRange(literal);
        column += literal.Length;
        return true;
      }
      case "rt_print_comma" when call.ArgCount == 0: {
        var padding = 14 - column % 14;
        if (padding > _MAX_BYTES - bytes.Count)
          return false;
        for (var i = 0; i < padding; ++i)
          bytes.Add((byte)' ');
        column += padding;
        return true;
      }
      case "rt_print_nl" when call.ArgCount == 0:
        if (bytes.Count > _MAX_BYTES - 2)
          return false;
        bytes.Add((byte)'\r');
        bytes.Add((byte)'\n');
        column = 0;
        return true;
      default:
        return false;
    }
  }
}
