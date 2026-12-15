namespace PowerBasic.Compiler.Emit;

/// <summary>O0396: order indivisible code regions by their resolved cross-unit import references.</summary>
internal static class ImportCallLayout {

  private readonly record struct Edge(int Caller, uint Operand, int Provider, uint Entry, ulong Weight);

  internal static IReadOnlyList<PbuFile> Plan(IReadOnlyList<PbuFile> units, PostLinkProfile profile,
      Func<string, (PbuFile Unit, PbuExport Export)?> resolve) {
    if (units.Count < 3)
      return units;

    var indices = new Dictionary<PbuFile, int>(ReferenceEqualityComparer.Instance);
    for (var index = 0; index < units.Count; ++index)
      indices.Add(units[index], index);
    var edges = CollectEdges(units, profile, resolve, indices);
    if (edges.Count == 0)
      return units;

    var order = Enumerable.Range(0, units.Count).ToArray();
    var sizes = units.Select(unit => ((ulong)unit.Code.Length + 1) & ~1UL).ToArray();
    var bases = new ulong[units.Count];
    var cost = Distance(order, sizes, bases, edges);
    // One insertion pass, with MAIN pinned. Only accept swaps that improve the actual
    // weighted operand-to-entry distance; ties keep the existing order.
    for (var index = 2; index < order.Length; ++index)
      for (var cursor = index; cursor > 1; --cursor) {
        (order[cursor - 1], order[cursor]) = (order[cursor], order[cursor - 1]);
        var candidate = Distance(order, sizes, bases, edges);
        if (candidate < cost) {
          cost = candidate;
          continue;
        }
        (order[cursor - 1], order[cursor]) = (order[cursor], order[cursor - 1]);
        break;
      }

    return order.Select(index => units[index]).ToArray();
  }

  private static List<Edge> CollectEdges(IReadOnlyList<PbuFile> units, PostLinkProfile profile,
      Func<string, (PbuFile Unit, PbuExport Export)?> resolve, IReadOnlyDictionary<PbuFile, int> indices) {
    var edges = new List<Edge>();
    for (var caller = 0; caller < units.Count; ++caller) {
      var unit = units[caller];
      foreach (var fixup in unit.Fixups) {
        // Malformed imports are diagnosed by the ordinary relocation path, not by the heuristic.
        if (fixup.Kind != PbuFixupKind.ImportCall || fixup.InData || fixup.Target >= unit.Imports.Count
            || fixup.Offset == 0 || (ulong)fixup.Offset + 2 > (ulong)unit.Code.Length
            || resolve(unit.Imports[fixup.Target].Name) is not { } target || ReferenceEquals(target.Unit, unit))
          continue;
        var weight = Weight(unit, fixup.Offset, profile);
        if (weight != 0)
          edges.Add(new(caller, fixup.Offset, indices[target.Unit], target.Export.CodeOffset, weight));
      }
    }
    return edges;
  }

  private static ulong Weight(PbuFile unit, uint operand, PostLinkProfile profile) {
    foreach (var block in unit.Fragments)
      if (operand >= block.Offset && (ulong)operand + 2 <= (ulong)block.Offset + block.Length
          && profile.BlockCounts.TryGetValue(new(block.Function, block.BlockId), out var count))
        return count;
    return 1; // opaque code or an unsampled block: one static reference
  }

  private static UInt128 Distance(IReadOnlyList<int> order, IReadOnlyList<ulong> sizes, ulong[] bases,
      IReadOnlyList<Edge> edges) {
    var next = 0UL;
    foreach (var index in order) {
      bases[index] = next;
      next += sizes[index];
    }
    UInt128 result = 0;
    foreach (var edge in edges) {
      var caller = bases[edge.Caller] + edge.Operand + 2;
      var provider = bases[edge.Provider] + edge.Entry;
      var distance = caller >= provider ? caller - provider : provider - caller;
      result += (UInt128)distance * edge.Weight;
    }
    return result;
  }
}
