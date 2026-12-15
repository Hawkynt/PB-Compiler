using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0158 — joins the ranges of visible call arguments and optimizes the callee.</summary>
public static class IpRangeProp {

  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    return Run(module, new IrModuleAnalysisManager(module), false).Changes;
  }

  /// <summary>Uses the shared call graph, with word narrowing only on the native word target.</summary>
  public static IrModulePassResult Run(IrModule module, IrModuleAnalysisManager analyses,
      bool narrowProvenWords) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(module, analyses.Module))
      throw new ArgumentException("Module analysis manager belongs to a different module.", nameof(analyses));

    var entries = analyses.Get(IrModuleAnalyses.ArgumentRanges);
    var pipeline = new IrFunctionPassPipeline()
      .Add("rangefold", RangeCheckElim.Run)
      .Add("conversion-rangefold", ConversionRangeCheckElim.Run);
    if (narrowProvenWords)
      pipeline.Add("narrow-proven", (function, local) => {
        var narrowed = ProvenIntegerNarrowing.Run(function, local.Get(IrAnalyses.Ranges));
        return narrowed == 0 ? IrPassResult.Unchanged : IrPassResult.Changed(narrowed);
      });

    var changes = 0;
    foreach (var function in module.Functions)
      if (function.Parameters.Any(entries.ContainsKey))
        changes += pipeline.RunWithEntryRanges(function, entries);

    return changes == 0 ? IrModulePassResult.Unchanged : IrModulePassResult.Changed(changes);
  }
}
