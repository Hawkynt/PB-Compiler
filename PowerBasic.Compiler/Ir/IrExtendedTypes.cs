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

  public static IrType? Find(IrFunction function) {
    if (IsExtended(function.ReturnType))
      return function.ReturnType;
    foreach (var argument in function.Parameters)
      if (IsExtended(argument.Type))
        return argument.Type;
    foreach (var block in function.Blocks)
      foreach (var instruction in block.Instructions) {
        if (IsExtended(instruction.Type))
          return instruction.Type;
        if (instruction is IrAlloca alloca && IsExtended(alloca.Allocated))
          return alloca.Allocated;
        if (instruction is IrGep { ElementType: { } element } && IsExtended(element))
          return element;
        foreach (var operand in instruction.Operands) {
          if (IsExtended(operand.Type))
            return operand.Type;
          if (operand is IrGlobalVariable global && IsExtended(global.ValueType))
            return global.ValueType;
          if (operand is IrFunction callee) {
            if (IsExtended(callee.ReturnType))
              return callee.ReturnType;
            foreach (var parameter in callee.Parameters)
              if (IsExtended(parameter.Type))
                return parameter.Type;
          }
        }
      }
    return null;
  }
}
