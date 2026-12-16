using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0259: preserve a legal native scatter prefix before scalar storage narrowing
/// and induction rewriting change the source-width memory layout. The prefix returns the
/// first unprocessed iteration; the original SSA loop handles failures and the tail.</summary>
internal static class ScatterStores {

  internal const string PrefixKernel = ".pbc.scatter32.prefix";

  public static int Run(IrModule module) {
    // This reserved declaration is introduced only by this pass, never by a source call.
    if (module.FindFunction(PrefixKernel) is not null)
      return 0;
    IrFunction? kernel = null;
    var changed = 0;
    foreach (var function in module.Functions.Where(fn => !fn.IsDeclaration).ToArray())
      foreach (var preheader in function.Blocks.ToArray()) {
        if (preheader.Terminator is not IrBr jump
            || ScatterLoopAnalysis.Match(function, preheader, jump.Target) is not { } loop)
          continue;
        kernel ??= module.AddFunction(new IrFunction(PrefixKernel, IrType.I32, [
          new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
          new IrArgument(IrType.Ptr, 2), new IrArgument(IrType.I32, 3),
          new IrArgument(IrType.I32, 4), new IrArgument(IrType.I32, 5),
        ]));
        var next = preheader.InsertBefore(new IrCall(IrType.I32, kernel, [
          loop.Indices, loop.Source, loop.Destination,
          new IrConstantInt(IrType.I32, loop.Start),
          new IrConstantInt(IrType.I32, loop.Trips),
          new IrConstantInt(IrType.I32, loop.DestinationCount),
        ]), jump);
        loop.Counter.RemoveIncoming(preheader);
        loop.Counter.AddIncoming(next, preheader);
        foreach (var offset in loop.ByteCounters) {
          var bytes = preheader.InsertBefore(new IrBinary(IrBinaryOp.Mul, next,
            new IrConstantInt(IrType.I32, 4)), jump);
          offset.RemoveIncoming(preheader);
          offset.AddIncoming(bytes, preheader);
        }
        ++changed;
      }
    return changed;
  }
}
