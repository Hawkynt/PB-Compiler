using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0380: identify procedure entries worth spending alignment bytes on.</summary>
public static class SelectiveFunctionAlignment {

  /// <summary>Returns the hot definition names without changing the module or its profile.</summary>
  public static IReadOnlySet<string> FindHotFunctions(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var hot = new HashSet<string>(StringComparer.Ordinal);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var caller in module.Functions) {
      if (caller.IsDeclaration || IrDominators.Build(caller) is not { } dominators)
        continue;
      var loops = IrLoopAnalysis.Build(caller, dominators);
      foreach (var block in dominators.ReversePostorder)
        foreach (var instruction in block.Instructions)
          if (instruction is IrCall { Callee: IrFunction { IsDeclaration: false } callee }) {
            var repeated = !seen.Add(callee.Name);
            if (repeated || loops.LoopFor(block) is not null)
              hot.Add(callee.Name);
          }
    }

    // Missing observations are not zero observations: retain the static estimate in that case.
    if (module.Profile is { } profile)
      foreach (var function in module.Functions)
        if (!function.IsDeclaration && function.Entry?.ProfileId is { } id
            && profile.BlockCounts.TryGetValue(new IrProfileBlockKey(function.Name, id), out var count)) {
          if (count >= 2)
            hot.Add(function.Name);
          else
            hot.Remove(function.Name);
        }
    return hot;
  }
}
