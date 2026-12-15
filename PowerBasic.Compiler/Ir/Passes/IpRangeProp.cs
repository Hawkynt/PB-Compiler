using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0158 — joins the ranges of visible call arguments and optimizes the callee.</summary>
public static class IpRangeProp {

  // Descending from whole type ranges is sound even if a recursive chain exhausts this budget.
  private const int _MAX_SWEEPS = 24;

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

    var graph = analyses.Get(IrModuleAnalyses.CallGraph);
    var candidates = module.Functions.Where(fn => !fn.IsDeclaration && !fn.HasErrorHandler
      && !fn.HasInlineAsm && graph.IsFullyVisible(fn) && graph.DirectCallsTo(fn).Count != 0
      && fn.Parameters.Any(IsSupported)).ToArray();
    var entries = Solve(candidates, graph);
    var changes = 0;
    foreach (var function in candidates) {
      if (!function.Parameters.Any(entries.ContainsKey))
        continue;
      var local = new IrAnalysisManager(function, null, entries);
      var folded = RangeCheckElim.Run(function, local);
      changes += folded.Changes;
      local.Invalidate(folded.PreservedAnalyses);
      var conversions = ConversionRangeCheckElim.Run(function, local);
      changes += conversions.Changes;
      local.Invalidate(conversions.PreservedAnalyses);
      if (narrowProvenWords)
        changes += ProvenIntegerNarrowing.Run(function, local.Get(IrAnalyses.Ranges));
    }

    return changes == 0 ? IrModulePassResult.Unchanged : IrModulePassResult.Changed(changes);
  }

  private static bool IsSupported(IrArgument parameter)
    => parameter.Type.IsInteger && parameter.Type.Bits < 64;

  private static Dictionary<IrArgument, ValueRange> Solve(IrFunction[] candidates, IrCallGraph graph) {
    var entries = new Dictionary<IrArgument, ValueRange>();
    for (var sweep = 0; sweep < _MAX_SWEEPS; ++sweep) {
      // Read only the previous snapshot: the answer does not depend on function enumeration order.
      var next = new Dictionary<IrArgument, ValueRange>(entries);
      var callers = new Dictionary<IrFunction, IrRangeAnalysis?>();
      var changed = false;
      foreach (var function in candidates) {
        var calls = graph.DirectCallsTo(function);
        for (var i = 0; i < function.Parameters.Count; ++i) {
          var parameter = function.Parameters[i];
          if (!IsSupported(parameter))
            continue;
          var before = entries.GetValueOrDefault(parameter, ValueRange.OfType(parameter.Type));
          var after = before.Meet(JoinArguments(parameter, i, calls, entries, callers));
          if (after.IsEmpty || after == before)
            continue;
          next[parameter] = after;
          changed = true;
        }
      }

      if (!changed)
        break;
      entries = next;
    }

    return entries;
  }

  private static ValueRange JoinArguments(IrArgument parameter, int index, IReadOnlyList<IrCall> calls,
      IReadOnlyDictionary<IrArgument, ValueRange> entries, Dictionary<IrFunction, IrRangeAnalysis?> callers) {
    var whole = ValueRange.OfType(parameter.Type);
    var joined = ValueRange.Bottom;
    foreach (var call in calls) {
      if (index >= call.ArgCount || !Equals(parameter.Type, call.GetOperand(index + 1).Type)
          || call.Parent is not { Parent: { } caller } block || caller.HasErrorHandler || caller.HasInlineAsm)
        return whole;

      if (!callers.TryGetValue(caller, out var ranges)) {
        ranges = new IrAnalysisManager(caller, null, entries).Get(IrAnalyses.Ranges);
        callers.Add(caller, ranges);
      }

      var range = ranges?.RangeAt(call.GetOperand(index + 1), block) ?? whole;
      // Do not infer that a call cannot execute from an empty local answer.
      if (range.IsEmpty)
        return whole;
      joined = joined.Join(range.Fit(parameter.Type));
      if (joined == whole)
        return whole;
    }

    return joined.IsEmpty ? whole : joined;
  }
}
