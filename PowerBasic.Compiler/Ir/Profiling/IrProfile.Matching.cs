namespace PowerBasic.Compiler.Ir.Profiling;

public sealed partial class IrProfile {

  private Dictionary<string, string>? _structure;

  /// <summary>Captures the structural identities of the IR at the profiling representation stage.</summary>
  public static IrProfile CreateFor(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    return new() { _structure = CaptureStructure(module) };
  }

  /// <summary>Returns a new profile containing only observations verified against current IR.</summary>
  public IrProfile MatchTo(IrModule module, out ProfileMatchReport report) {
    ArgumentNullException.ThrowIfNull(module);
    var result = CreateFor(module);
    var blocks = new HashSet<IrProfileBlockKey>();
    var edges = new HashSet<IrProfileEdgeKey>();
    var calls = new HashSet<IrProfileCallKey>();
    var totalBlocks = 0;
    foreach (var function in module.Functions) {
      totalBlocks += function.Blocks.Count;
      if (!ProfileStructure.Matches(this._structure, result._structure!, function.Name))
        continue;
      CollectSites(function, blocks, edges, calls);
    }

    foreach (var (key, count) in this._blockCounts)
      if (blocks.Contains(key))
        result._blockCounts.Add(key, count);
    foreach (var (key, count) in this._edgeCounts)
      if (edges.Contains(key))
        result._edgeCounts.Add(key, count);
    foreach (var (key, count) in this._callCounts)
      if (calls.Contains(key))
        result._callCounts.Add(key, count);

    report = new(result._blockCounts.Count, this._blockCounts.Count - result._blockCounts.Count,
      result._edgeCounts.Count, this._edgeCounts.Count - result._edgeCounts.Count,
      result._callCounts.Count, this._callCounts.Count - result._callCounts.Count,
      totalBlocks - result._blockCounts.Count);
    return result;
  }

  private static void CollectSites(IrFunction function, HashSet<IrProfileBlockKey> blocks,
      HashSet<IrProfileEdgeKey> edges, HashSet<IrProfileCallKey> calls) {
    foreach (var block in function.Blocks) {
      if (block.ProfileId is not { } id)
        continue;
      blocks.Add(new(function.Name, id));
      foreach (var target in block.Successors)
        if (ReferenceEquals(target.Parent, function) && target.ProfileId is { } targetId)
          edges.Add(new(function.Name, id, targetId));

      var ordinal = 0;
      foreach (var instruction in block.Instructions)
        if (instruction is IrCall call) {
          if (call.Callee is IrFunction callee)
            calls.Add(new(function.Name, id, ordinal, callee.Name));
          ++ordinal;
        }
    }
  }

  private static Dictionary<string, string> CaptureStructure(IrModule module) {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var group in module.Functions.GroupBy(function => function.Name, StringComparer.Ordinal)) {
      var functions = group.Take(2).ToArray();
      if (functions.Length != 1 || functions[0].IsDeclaration)
        continue;
      var function = functions[0];
      if (function.Blocks.Any(block => block.ProfileId is null))
        continue;
      result.Add(function.Name, ProfileStructure.Fingerprint(new {
        module.Dialect,
        module.EffectiveDialect,
        Entry = function.Entry?.ProfileId,
        Blocks = function.Blocks.OrderBy(block => block.ProfileId).Select(block => new {
          block.ProfileId, block.Label, Successors = block.Successors.Select(target => target.ProfileId).ToArray(),
        }).ToArray(),
        Body = IrPrinter.PrintProfileStructure(function),
      }));
    }
    return result;
  }

  private static bool SameStructure(Dictionary<string, string>? left, Dictionary<string, string>? right)
    => left is null ? right is null : right is not null && left.Count == right.Count
      && left.All(entry => right.TryGetValue(entry.Key, out var value) && value == entry.Value);
}
