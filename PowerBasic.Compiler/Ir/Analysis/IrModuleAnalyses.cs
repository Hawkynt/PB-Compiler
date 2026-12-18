namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>First-class cached analyses over a complete IR module.</summary>
public static class IrModuleAnalyses {
  /// <summary>Function facts for interprocedural queries, owned by the module analysis lifetime.
  /// Invalidating this key discards all function caches, including facts derived from module summaries.</summary>
  public static readonly IrModuleAnalysisKey<IReadOnlyDictionary<IrFunction, IrAnalysisManager>> FunctionAnalyses = new(
    "function-analyses",
    static (module, analyses) => {
      var functions = new Dictionary<IrFunction, IrAnalysisManager>(ReferenceEqualityComparer.Instance);
      foreach (var function in module.Functions)
        functions.Add(function, new IrAnalysisManager(function, analyses));
      return functions;
    });

  public static readonly IrModuleAnalysisKey<IrCallGraph> CallGraph = new(
    "call-graph",
    static (module, _) => IrCallGraph.Build(module));

  public static readonly IrModuleAnalysisKey<global::PowerBasic.Compiler.Ir.Passes.FunctionSummaries> FunctionSummaries = new(
    "function-summaries",
    static (module, analyses) =>
      global::PowerBasic.Compiler.Ir.Passes.FunctionSummaries.Compute(module, analyses.Get(CallGraph)));

  /// <summary>O0260 — per-parameter and procedure-local reference capture facts.</summary>
  public static readonly IrModuleAnalysisKey<IrEscapeAnalysis> Escape = new(
    "escape", static (module, _) => IrEscapeAnalysis.Compute(module));
  internal static readonly IrModuleAnalysisKey<IReadOnlyDictionary<IrArgument, ValueRange>> ArgumentRanges = new(
    "argument-ranges",
    static (module, analyses) => IrInterproceduralRangeAnalysis.Build(module, analyses.Get(CallGraph)));

  public static readonly IrModuleAnalysisKey<IrRecursiveArgumentEvolution> RecursiveArgumentEvolution = new(
    "recursive-argument-evolution",
    static (module, analyses) => IrRecursiveArgumentEvolution.Build(module, analyses.Get(CallGraph)));

  public static readonly IrModuleAnalysisKey<IrWholeProgramReachability> Reachability = new(
    "whole-program-reachability",
    static (module, analyses) => IrWholeProgramReachability.Build(module, analyses.Get(CallGraph)));

  public static readonly IrModuleAnalysisKey<IrFunctionTargetAnalysis> FunctionTargets = new(
    "function-targets",
    static (module, analyses) => new IrFunctionTargetAnalysis(module, analyses.Get(CallGraph)));
}
