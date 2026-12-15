namespace PowerBasic.Compiler.Backend;

/// <summary>O0388: place already-proven tail transfers close to their targets before x86 emission.</summary>
internal static class TailCallLayout {

  private readonly record struct Edge(int Source, int Target, long ReturnOffset, ulong Weight);

  public static IReadOnlyList<T> Order<T>(IReadOnlyList<T> items, Func<T, X86MachineFunction> machineOf,
      bool optimize) {
    if (!optimize || items.Count < 2)
      return items;

    var functions = items.Select(machineOf).ToArray();
    var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    for (var index = 0; index < functions.Length; ++index)
      if (!names.TryAdd(functions[index].Name, index)
          || functions[index].AllInstructions.Any(i => i.Opcode == MOpcode.InlineAsm))
        return items;

    var sizes = new long[functions.Length];
    var edges = CollectEdges(functions, names, sizes);
    if (edges.Count == 0)
      return items;

    var order = Enumerable.Range(0, items.Count).ToList();
    var cost = Distance(order, sizes, edges);
    // Each selected tail site is one static hot edge (or its measured execution count).
    // Visit heavier sites first; ties retain the original function/block traversal order.
    foreach (var edge in edges.OrderByDescending(e => e.Weight)) {
      var best = order;
      foreach (var after in new[] { true, false }) {
        var candidate = new List<int>(order);
        candidate.Remove(edge.Target);
        candidate.Insert(candidate.IndexOf(edge.Source) + (after ? 1 : 0), edge.Target);
        if (candidate.SequenceEqual(order))
          continue;
        var candidateCost = Distance(candidate, sizes, edges);
        if (candidateCost >= cost)
          continue;
        best = candidate;
        cost = candidateCost;
      }
      order = best;
    }

    return order.Select(index => items[index]).ToArray();
  }

  private static List<Edge> CollectEdges(IReadOnlyList<X86MachineFunction> functions,
      IReadOnlyDictionary<string, int> names, long[] sizes) {
    var edges = new List<Edge>();
    for (var source = 0; source < functions.Count; ++source) {
      // This is a placement heuristic, not a byte encoder. The actual prologue, teardown and
      // branch widths remain the assembler's responsibility.
      var offset = 1L;
      foreach (var block in functions[source].Blocks)
        foreach (var instruction in block.Instructions) {
          ++offset;
          if (instruction.Opcode == MOpcode.Ret
              && instruction.Operands is [MOperand.LabelRef target, MOperand.Immediate]
              && names.TryGetValue(target.Name, out var destination) && destination != source
              && block.ExecutionCount != 0)
            edges.Add(new(source, destination, offset, block.ExecutionCount ?? 1));
        }
      sizes[source] = offset;
    }
    return edges;
  }

  private static UInt128 Distance(IReadOnlyList<int> order, IReadOnlyList<long> sizes,
      IReadOnlyList<Edge> edges) {
    var starts = new long[order.Count];
    var offset = 0L;
    foreach (var index in order) {
      starts[index] = offset;
      offset += sizes[index];
    }

    UInt128 distance = 0;
    foreach (var edge in edges) {
      var span = Math.Abs(starts[edge.Target] - (starts[edge.Source] + edge.ReturnOffset));
      distance += (UInt128)span * edge.Weight;
    }
    return distance;
  }
}
