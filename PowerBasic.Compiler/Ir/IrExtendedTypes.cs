namespace PowerBasic.Compiler.Ir;

/// <summary>Finds extended values before entering scalar-only analysis or machine lowering.</summary>
internal static class IrExtendedTypes {
  internal static bool IsExtended(IrType type) => type.IsVector || type.IsInteger && type.Bits > 64;

  public static IrType? Find(IrModule module) {
    foreach (var global in module.Globals)
      if (IsExtended(global.ValueType))
        return global.ValueType;
    foreach (var function in module.Functions)
      if (Find(function) is { } extended)
        return extended;
    return null;
  }

  public static IrType? Find(IrFunction function) => Find(function, IsExtended);

  internal static IrType? Find(IrFunction function, Func<IrType, bool> matches) {
    if (matches(function.ReturnType))
      return function.ReturnType;
    foreach (var argument in function.Parameters)
      if (matches(argument.Type))
        return argument.Type;
    foreach (var block in function.Blocks)
      foreach (var instruction in block.Instructions) {
        if (matches(instruction.Type))
          return instruction.Type;
        if (instruction is IrAlloca alloca && matches(alloca.Allocated))
          return alloca.Allocated;
        if (instruction is IrGep { ElementType: { } element } && matches(element))
          return element;
        foreach (var operand in instruction.Operands) {
          if (matches(operand.Type))
            return operand.Type;
          if (operand is IrGlobalVariable global && matches(global.ValueType))
            return global.ValueType;
          if (operand is IrFunction callee) {
            if (matches(callee.ReturnType))
              return callee.ReturnType;
            foreach (var parameter in callee.Parameters)
              if (matches(parameter.Type))
                return parameter.Type;
          }
        }
      }
    return null;
  }
}
