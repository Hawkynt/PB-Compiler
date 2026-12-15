namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0025 — evaluates calls to pure integer functions with constant arguments using the
/// same bounded, fixed-width interpreter as O0332. Faulting or unsupported calls remain at runtime.</summary>
public static class PureCallEvaluation {

  private const int _STEP_BUDGET = 200_000;
  private const int _DEPTH_BUDGET = 256;

  /// <summary>Folds constant-argument calls to pure functions; returns the number folded.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var purity = new Dictionary<IrFunction, bool>(ReferenceEqualityComparer.Instance);
    var folded = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration
        && !function.HasErrorHandler && !function.HasInlineAsm))
      foreach (var call in function.AllInstructions.OfType<IrCall>().ToList()) {
        if (call.Parent is null || call.Callee is not IrFunction callee
            || !IrCompileTimeEvaluator.SupportedCall(call, callee)
            || !call.Args.All(argument => argument is IrConstantInt))
          continue;
        if (!purity.TryGetValue(callee, out var isPure)) {
          isPure = IrCompileTimeEvaluator.IsPureGraph(module, callee);
          purity.Add(callee, isPure);
        }
        if (!isPure)
          continue;
        var steps = _STEP_BUDGET;
        var arguments = call.Args.Cast<IrConstantInt>().Select(argument => argument.Value).ToArray();
        if (!IrCompileTimeEvaluator.TryEvaluate(callee, arguments, ref steps, 0, _DEPTH_BUDGET, out var result))
          continue;
        var answer = call.Type.Bits == 1 ? result : IrConstFold.Wrap(result, call.Type);
        call.ReplaceAllUsesWith(new IrConstantInt(call.Type, answer));
        call.EraseFromParent();
        ++folded;
      }
    return folded;
  }
}
