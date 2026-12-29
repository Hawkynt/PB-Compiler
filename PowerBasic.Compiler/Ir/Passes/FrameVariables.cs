namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// The zero start of a procedure's variables, for a pass that turns a procedure entry into a point inside
/// another one. A frame is cleared once, by the prologue; an entry that became part of a loop has to clear
/// its variables itself on every pass (#1034).
/// </summary>
internal static class FrameVariables {

  private const string _MEMSET = "llvm.memset.p0.i32";

  /// <summary>The largest variable cleared element by element, which keeps it open to scalar replacement.</summary>
  private const int _MAX_STORES = 8;

  /// <summary>Whether <see cref="Clear"/> can clear the variable without a store per element of a long array.</summary>
  public static bool ClearsCheaply(IrAlloca variable) => variable.Count <= _MAX_STORES || HasFixedSize(variable.Allocated);

  /// <summary>Clears <paramref name="variables"/> in front of <paramref name="before"/>.</summary>
  public static void Clear(IrModule? module, IEnumerable<IrAlloca> variables, IrInstruction before) {
    var block = before.Parent!;
    foreach (var variable in variables) {
      var type = variable.Allocated;
      if (module is null || variable.Count == 1 || !HasFixedSize(type) || (variable.Count <= _MAX_STORES && type != IrType.I8)) {
        for (var i = 0; i < variable.Count; ++i) {
          IrValue element = i == 0 ? variable
            : block.InsertBefore(new IrGep(variable, new IrConstantInt(IrType.I16, i), type), before);
          block.InsertBefore(new IrStore(Zero(type), element), before);
        }
        continue;
      }
      var memset = module.FindFunction(_MEMSET) ?? module.AddFunction(new IrFunction(_MEMSET, IrType.Void, [
        new IrArgument(IrType.Ptr, 0, "p0"), new IrArgument(IrType.I8, 1, "p1"),
        new IrArgument(IrType.I32, 2, "p2"), new IrArgument(IrType.I1, 3, "p3")]));
      block.InsertBefore(new IrCall(IrType.Void, memset, [variable, new IrConstantInt(IrType.I8, 0),
        new IrConstantInt(IrType.I32, (long)variable.Count * (type.Bits / 8)), new IrConstantInt(IrType.I1, 0)]), before);
    }
  }

  /// <summary>A pointer's width, and an extended float's padding, are the target's own.</summary>
  private static bool HasFixedSize(IrType type) => (type.IsInteger || type.IsFloat) && type.Bits is 8 or 16 or 32 or 64;

  private static IrValue Zero(IrType type)
    => type.IsFloat ? new IrConstantFloat(type, 0.0)
      : type.IsPointer ? new IrNullPtr(type)
      : new IrConstantInt(type, 0);
}
