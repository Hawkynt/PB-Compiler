using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>A natural loop's local literal region. Null denotes the ordinary cold pool.</summary>
internal readonly record struct LiteralPoolRegion(string Function, string LoopHeader);

/// <summary>O0394 — static literal temperature and safe native island planning.</summary>
internal static class LiteralPoolPlacement {
  internal static bool CanPlace(IrModule module)
    => module.ProcedureLoweringDeclines.Count == 0 && module.Functions.All(function =>
      (!function.IsDeclaration || StorageNarrowing.IsRuntimeName(function.Name))
      && !StorageNarrowing.HasRawAddressObservation(function));

  internal static void Classify(IEnumerable<IrGlobalVariable> literals) {
    var analyses = new Dictionary<IrFunction, IrLoopAnalysis>();
    foreach (var literal in literals) {
      literal.HotLiteralRegion = null;
      if (literal.FloatingValues is not null || literal.Count > literal.Bytes!.Length)
        continue;
      var depth = 0;
      foreach (var user in literal.Users) {
        if (user.Parent is not { } block || block.Parent is not { } function)
          continue;
        if (!analyses.TryGetValue(function, out var loops))
          analyses[function] = loops = new IrAnalysisManager(function).Get(IrAnalyses.Loops);
        if (loops.LoopFor(block) is not { } loop)
          continue;
        var region = new LiteralPoolRegion(function.Name, loop.Header.Label);
        if (loop.Depth < depth || loop.Depth == depth && literal.HotLiteralRegion is { } current
            && Compare(region, current) >= 0)
          continue;
        literal.HotLiteralRegion = region;
        depth = loop.Depth;
      }
    }
  }

  private static int Compare(LiteralPoolRegion left, LiteralPoolRegion right) {
    var function = StringComparer.Ordinal.Compare(left.Function, right.Function);
    return function != 0 ? function : StringComparer.Ordinal.Compare(left.LoopHeader, right.LoopHeader);
  }

  internal static Dictionary<IrBasicBlock, List<IrGlobalVariable>> ForFunction(
      IrFunction function, IEnumerable<IrGlobalVariable> globals)
    => ForFunction(function, function.Blocks, globals);

  /// <summary>Plans islands for <paramref name="order"/>, the physical block order actually emitted.</summary>
  internal static Dictionary<IrBasicBlock, List<IrGlobalVariable>> ForFunction(
      IrFunction function, IReadOnlyList<IrBasicBlock> order, IEnumerable<IrGlobalVariable> globals)
    => Plan(function.Name, order, globals, block => block.Label,
      index => order[index].Terminator is IrRet
        || order[index].Terminator is IrBr branch
        && (index + 1 == order.Count || !ReferenceEquals(branch.Target, order[index + 1])),
      (block, global) => block.Instructions.Any(instruction => instruction.Operands.Contains(global)));

  internal static Dictionary<TBlock, List<IrGlobalVariable>> Plan<TBlock>(
      string function, IReadOnlyList<TBlock> blocks, IEnumerable<IrGlobalVariable> globals,
      Func<TBlock, string> label, Func<int, bool> isSafe, Func<TBlock, IrGlobalVariable, bool> references)
      where TBlock : notnull {
    var result = new Dictionary<TBlock, List<IrGlobalVariable>>();
    var hot = globals.Where(global => global.HotLiteralRegion is { } region && region.Function == function)
      .OrderBy(global => global.Name, StringComparer.Ordinal).ToArray();
    if (hot.Length == 0)
      return result;
    var indices = Enumerable.Range(0, blocks.Count).ToArray();
    var safe = indices.Where(isSafe).ToArray();
    if (safe.Length == 0)
      return result;
    foreach (var global in hot) {
      var header = indices.FirstOrDefault(index => label(blocks[index]) == global.HotLiteralRegion!.Value.LoopHeader, 0);
      var consumer = indices.Where(index => references(blocks[index], global))
        .OrderBy(index => Math.Abs(index - header)).ThenBy(index => index).FirstOrDefault(-1);
      if (consumer < 0)
        continue;
      var boundary = safe.OrderBy(index => Math.Abs(index - consumer))
        .ThenBy(index => index < consumer).ThenBy(index => index).First();
      var block = blocks[boundary];
      if (!result.TryGetValue(block, out var literals))
        result[block] = literals = [];
      literals.Add(global);
    }
    return result;
  }
}
