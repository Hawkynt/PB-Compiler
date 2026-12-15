namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>The numeric ARRAY SORT/SCAN parameter-block ABI used by recognized whole-loop idioms.</summary>
internal static class NumericArrayIdiomRuntime {

  public static void EmitHeader(IrModule module, IrBuilder builder, IrValue storage, IrType element, int count) {
    var descriptor = builder.Call(IrType.I16,
      Declare(module, "rt_arr_desc", IrType.I16, IrType.Ptr, IrType.I16, IrType.I16, IrType.I16),
      storage, Word(0), Word(2), Word(count));
    Store(module, builder, "rt_arpb", descriptor, IrType.I16);
    Store(module, builder, "rt_arpb_start", Word(0), IrType.I16);
    Store(module, builder, "rt_arpb_count", Word(count), IrType.I16);
    Store(module, builder, "rt_num_tagdesc", Word(0), IrType.I16);
    Store(module, builder, "rt_num_kind", Byte(0), IrType.I8);
    Store(module, builder, "rt_num_size", Byte(2), IrType.I8);
    Store(module, builder, "rt_num_load", Byte(element.IsUnsigned ? 4 : 2), IrType.I8);
  }

  public static IrFunction Declare(IrModule module, string name, IrType result, params IrType[] parameters)
    => module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, result,
      parameters.Select((type, index) => new IrArgument(type, index))));

  public static void Store(IrModule module, IrBuilder builder, string name, IrValue value, IrType cellType)
    => builder.Store(value, module.FindGlobal(name) ?? module.AddGlobal(new IrGlobalVariable(name, cellType)));

  private static IrConstantInt Word(int value) => new(IrType.I16, value);
  private static IrConstantInt Byte(int value) => new(IrType.I8, value);
}
