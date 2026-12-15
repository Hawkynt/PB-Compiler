namespace PowerBasic.Compiler.Ir;

/// <summary>Proves the initial DOS whole-program subset can be re-emitted without native storage.</summary>
internal static class DosIrLink {

  private const string _PRIVATE_PREFIX = ".lto.unit.";

  public static bool CanCapture(IrModule module) {
    if (module.ProcedureLoweringDeclines.Count != 0
        || module.FindFunction("main") is not { IsDeclaration: false }
        || module.Globals.Any(global => !IsUnitGlobal(global)))
      return false;
    return module.Functions.Where(function => function.Name != "main").All(IsUnitFunction);
  }

  public static bool CanCloneMain(IrModule module)
    => module.ProcedureLoweringDeclines.Count == 0
       && module.Functions.All(IsCloneable)
       && module.Globals.All(global => !global.Name.StartsWith(_PRIVATE_PREFIX, StringComparison.Ordinal));

  public static bool PrepareUnit(IrModule unit, int ordinal, IReadOnlySet<string> exports) {
    if (!CanCapture(unit) || unit.FindFunction("main") is not { } entry)
      return false;
    var definitions = unit.Functions.Where(function => !function.IsDeclaration && function != entry)
      .Select(function => function.Name).ToArray();
    if (definitions.Length != exports.Count || !exports.SetEquals(definitions))
      return false;

    entry.ClearBody();
    unit.RemoveFunction(entry);
    foreach (var declaration in unit.Functions.Where(function => function.IsDeclaration && function.HasNoUsers).ToArray())
      unit.RemoveFunction(declaration);
    foreach (var global in unit.Globals.Where(IsPrivateCell))
      global.Name = $"{_PRIVATE_PREFIX}{ordinal}.{global.Name}";
    return true;
  }

  public static bool IsClosed(IrModule module)
    => module.Functions.Where(function => function.IsDeclaration && !function.HasNoUsers)
      .All(function => function.Name.StartsWith("rt_", StringComparison.Ordinal)
        || function.Name.StartsWith("llvm.", StringComparison.Ordinal));

  public static bool IsImportedCell(IrGlobalVariable global)
    => global.Name.StartsWith(_PRIVATE_PREFIX, StringComparison.Ordinal) && CellBytes(global) > 0;

  public static int CellBytes(IrGlobalVariable global) {
    if (global.Count <= 0 || !global.IsZeroInitialized || global.HasConstantInitializer)
      return 0;
    var type = global.ValueType;
    var elementBytes = type.IsPointer && type.AddressSpace == 0 ? 2
      : type.IsInteger || type.IsFloat ? (type.Bits + 7) / 8 : 0;
    var bytes = (long)elementBytes * global.Count;
    return bytes is > 0 and <= ushort.MaxValue ? (int)bytes : 0;
  }

  private static bool IsPrivateCell(IrGlobalVariable global)
    => (global.Name.StartsWith("g.", StringComparison.Ordinal)
        || global.Name.StartsWith("static.", StringComparison.Ordinal)
        || global.Name.StartsWith(".dyn.", StringComparison.Ordinal))
       && CellBytes(global) > 0;

  private static bool IsUnitGlobal(IrGlobalVariable global)
    => IsPrivateCell(global)
       || (global.Name.StartsWith(".str", StringComparison.Ordinal) && global.Bytes is not null
           && global.ValueType.Equals(IrType.I8))
       || (global.Name.StartsWith("rt_", StringComparison.Ordinal) && global.IsZeroInitialized
           && !global.HasConstantInitializer);

  private static bool IsNearPointer(IrType type) => type.IsPointer && type.AddressSpace == 0;

  private static bool IsAbiParameter(IrType type)
    => IsNearPointer(type) || type is { IsInteger: true, Bits: 16 or 32 }
       || type is { IsIeeeFloat: true, Bits: 32 or 64 };

  private static bool IsUnitFunction(IrFunction function) {
    if (!IsCloneable(function))
      return false;
    if (function.IsDeclaration && (function.Name.StartsWith("rt_", StringComparison.Ordinal)
        || function.Name.StartsWith("llvm.", StringComparison.Ordinal)))
      return true;
    return function.Convention == IrCallConvention.Basic && !function.IsVarArgs
       && (function.ReturnType.IsVoid || IsNearPointer(function.ReturnType)
           || function.ReturnType is { IsInteger: true, Bits: 8 or 16 or 32 }
           || function.ReturnType is { IsIeeeFloat: true, Bits: 32 or 64 or 80 })
       && function.Parameters.All(parameter => IsAbiParameter(parameter.Type));
  }

  private static bool IsCloneable(IrFunction function)
    => !function.HasInlineAsm && !function.HasErrorHandler && !function.ReturnsClosure
       && function.AllInstructions.All(instruction => instruction is
         IrFNeg or IrBinary or IrCmp or IrCast or IrLoad or IrStore or IrGep or IrFarPtr
         or IrPhi or IrSelect or IrCall or IrRet or IrBr or IrCondBr or IrSwitch or IrIndirectBr
         or IrUnreachable or IrAlloca { EnvRole: ClosureEnvRole.None })
       && function.AllInstructions.All(instruction =>
         instruction is not IrCall call || call.Callee is IrFunction)
       && function.Users.All(user => user is IrCall call && ReferenceEquals(call.Callee, function)
         && !call.Args.Any(argument => ReferenceEquals(argument, function)))
       && function.AllInstructions.All(instruction =>
         instruction.Operands.All(operand => operand is not (IrFarEntry or IrBlockAddress)));

}
