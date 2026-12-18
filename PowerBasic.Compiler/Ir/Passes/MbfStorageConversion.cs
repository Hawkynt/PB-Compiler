namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Microsoft Binary Format on a machine with no MBF routines of its own: the flat targets (x86-32,
/// x64, the 6502). MBF is a storage format only - the lowering reads a cell as <c>MbfToFP(load)</c> and
/// writes one as <c>store(FPToMbf(v))</c> - so each of those pairs becomes a call to the portable
/// runtime's conversion, the same four entries the DOS runtime answers (<c>rt_mbf32_load</c>,
/// <c>rt_mbf64_load</c>, <c>rt_mbf32_store</c>, <c>rt_mbf64_store</c>). A cell copied without
/// conversion stays a plain four- or eight-byte copy.
///
/// <para>
/// A load answers the cell's exact value in EXTENDED, as <c>rt_mbfld</c>/<c>rt_mbfld8</c> leave it on
/// the x87; an MBF DOUBLE has 55 significand bits, more than an IEEE DOUBLE holds, so a conversion
/// that is only widened again to EXTENDED is answered with the exact value rather than rounded to a
/// DOUBLE first - which is what the DOS build computes with.
/// </para>
/// </summary>
public static class MbfStorageConversion {

  /// <summary>Rewrites every conversion shape; answers why one cannot be, or null.</summary>
  public static string? Run(IrModule module) {
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList())
      foreach (var block in function.Blocks)
        foreach (var instruction in block.Instructions.ToList())
          switch (instruction) {
            case IrCast { Op: IrCastOp.MbfToFP, Value: IrLoad { Type.IsMbf: true } load } cast:
              ConvertLoad(module, block, cast, load);
              break;
            case IrStore { Value: IrCast { Op: IrCastOp.FPToMbf } cast } store:
              ConvertStore(module, block, store, cast);
              break;
          }
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration))
      foreach (var instruction in function.Blocks.SelectMany(block => block.Instructions))
        if (instruction is IrCast { Op: IrCastOp.MbfToFP or IrCastOp.FPToMbf } cast)
          return $"a Microsoft Binary Format conversion ({cast.Op}) that does not read or write a cell, in '{function.Name}'";
    return null;
  }

  private static IrFunction Runtime(IrModule module, string name, IrType returnType, params IrType[] parameters)
    => module.FindFunction(name)
      ?? module.AddFunction(new IrFunction(name, returnType, parameters.Select((type, i) => new IrArgument(type, i))));

  private static void ConvertLoad(IrModule module, IrBasicBlock block, IrCast cast, IrLoad load) {
    var routine = Runtime(module, load.Type.Bits == 64 ? "rt_mbf64_load" : "rt_mbf32_load", IrType.F80, IrType.Ptr);
    var exact = block.InsertBefore(new IrCall(IrType.F80, routine, [load.Pointer]), cast);
    // a widening back to EXTENDED sees the cell's exact value, not a rounded DOUBLE
    foreach (var user in cast.Users.ToList())
      if (user is IrCast { Op: IrCastOp.FPExt } widening && widening.Type.Equals(IrType.F80)) {
        widening.ReplaceAllUsesWith(exact);
        widening.EraseFromParent();
      }
    if (cast.Users.Count != 0) {
      IrValue value = cast.Type.Equals(IrType.F80)
        ? exact
        : block.InsertBefore(new IrCast(IrCastOp.FPTrunc, exact, cast.Type), cast);
      cast.ReplaceAllUsesWith(value);
    }
    cast.EraseFromParent();
    if (load.Users.Count == 0)
      load.EraseFromParent();
  }

  private static void ConvertStore(IrModule module, IrBasicBlock block, IrStore store, IrCast cast) {
    var routine = Runtime(module, cast.Type.Bits == 64 ? "rt_mbf64_store" : "rt_mbf32_store", IrType.Void, IrType.F80, IrType.Ptr);
    var value = cast.Value.Type.Equals(IrType.F80)
      ? cast.Value
      : block.InsertBefore(new IrCast(IrCastOp.FPExt, cast.Value, IrType.F80), store);
    block.InsertBefore(new IrCall(IrType.Void, routine, [value, store.Pointer]), store);
    store.EraseFromParent();
    if (cast.Users.Count == 0)
      cast.EraseFromParent();
  }
}
