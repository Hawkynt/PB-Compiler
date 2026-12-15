namespace PowerBasic.Compiler.Ir;

/// <summary>Proves the initial DOS whole-program subset can be re-emitted without native storage.</summary>
internal static class DosIrLink {

  private const string _PRIVATE_PREFIX = ".lto.unit.";

  public static bool CanCapture(IrModule module) {
    if (module.ProcedureLoweringDeclines.Count != 0
        || module.FindFunction("main") is not { IsDeclaration: false }
        || module.Globals.Any(global => !IsPrivateCell(global)))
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
    foreach (var global in unit.Globals)
      global.Name = $"{_PRIVATE_PREFIX}{ordinal}.{global.Name}";
    return true;
  }

  public static bool IsClosed(IrModule module)
    => module.Functions.Where(function => function.IsDeclaration && !function.HasNoUsers)
      .All(function => function.Name.StartsWith("rt_", StringComparison.Ordinal)
        || function.Name.StartsWith("llvm.", StringComparison.Ordinal));

  public static bool IsImportedCell(IrGlobalVariable global)
    => global.Name.StartsWith(_PRIVATE_PREFIX, StringComparison.Ordinal)
       && global is { Count: 1, IsZeroInitialized: true, HasConstantInitializer: false }
       && IsInteger(global.ValueType);

  private static bool IsPrivateCell(IrGlobalVariable global)
    => (global.Name.StartsWith("g.", StringComparison.Ordinal)
        || global.Name.StartsWith("static.", StringComparison.Ordinal))
       && global is { Count: 1, IsZeroInitialized: true, HasConstantInitializer: false }
       && IsInteger(global.ValueType);

  private static bool IsInteger(IrType type)
    => type.IsInteger && type.Bits is 1 or 8 or 16 or 32;

  private static bool IsNearPointer(IrType type) => type.IsPointer && type.AddressSpace == 0;

  private static bool IsAbiInteger(IrType type) => type.IsInteger && type.Bits is 16 or 32;

  private static bool IsUnitFunction(IrFunction function) {
    // The unit's synthetic entry can declare runtime functions; they are unused once the entry is
    // removed. Actual unit procedures must use the source-independent scalar ABI.
    if (function.IsDeclaration && function.Name.StartsWith("rt_", StringComparison.Ordinal))
      return function.HasNoUsers || function.Users.All(user => user.Parent?.Parent?.Name == "main");
    return IsCloneable(function) && function.Convention == IrCallConvention.Basic
       && !function.IsVarArgs
       && (function.ReturnType.IsVoid || IsAbiInteger(function.ReturnType))
       && function.Parameters.All(parameter => IsAbiInteger(parameter.Type) || IsNearPointer(parameter.Type))
       && function.AllInstructions.All(IsUnitInstruction);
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

  private static bool IsUnitInstruction(IrInstruction instruction) => instruction switch {
    IrAlloca alloca => alloca.Count == 1 && IsInteger(alloca.Allocated),
    IrLoad load => IsInteger(load.Type) && IsNearPointer(load.Pointer.Type),
    IrStore store => IsInteger(store.Value.Type) && IsNearPointer(store.Pointer.Type),
    IrBinary binary => IsInteger(binary.Type),
    IrCmp cmp => IsInteger(cmp.Lhs.Type) && IsInteger(cmp.Rhs.Type),
    IrCast cast => IsInteger(cast.Type) && IsInteger(cast.Value.Type),
    IrPhi phi => IsInteger(phi.Type),
    IrSelect select => IsInteger(select.Type),
    IrCall call => call.Callee is IrFunction callee && call.Convention == IrCallConvention.Basic
      && !callee.Name.StartsWith("rt_", StringComparison.Ordinal)
      && !callee.Name.StartsWith("llvm.", StringComparison.Ordinal),
    IrRet ret => !ret.HasValue || IsInteger(ret.Value!.Type),
    IrBr or IrCondBr or IrSwitch or IrUnreachable => true,
    _ => false,
  };
}
