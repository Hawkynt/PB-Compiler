namespace PowerBasic.Compiler.Backend;

/// <summary>O0385: chain already-proved terminal tail transfers without changing machine CFGs.</summary>
internal static class CrossFunctionFallthrough {

  internal static IReadOnlyList<(IrMachineFunction Function, bool IsFallThroughTarget)> Plan(
      IReadOnlyList<IrMachineFunction> functions, bool optimize) {
    var original = functions.Select(function => (Function: function, IsFallThroughTarget: false)).ToArray();
    if (!optimize || functions.Count < 2 || functions.Any(function => function.Source.HasInlineAsm))
      return original;

    var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    for (var index = 0; index < functions.Count; ++index)
      if (!byName.TryAdd(functions[index].Source.Name, index))
        return original; // an ambiguous entry is not a layout edge

    var next = new int[functions.Count];
    var previous = new int[functions.Count];
    Array.Fill(next, -1);
    Array.Fill(previous, -1);

    // Every source can contribute at most one edge and every target can accept at most one.
    // Reject cycle-closing edges: even a mutual tail recursion needs one explicit back jump.
    for (var index = 0; index < functions.Count; ++index) {
      var last = functions[index].Function.Blocks.LastOrDefault()?.Instructions.LastOrDefault();
      if (last is not { Opcode: MOpcode.Ret, Operands: [MOperand.LabelRef target, MOperand.Immediate] }
          || !byName.TryGetValue(target.Name, out var destination)
          || previous[destination] >= 0 || ClosesCycle(next, index, destination))
        continue;
      next[index] = destination;
      previous[destination] = index;
    }

    var result = new List<(IrMachineFunction Function, bool IsFallThroughTarget)>(functions.Count);
    for (var index = 0; index < functions.Count; ++index) {
      if (previous[index] >= 0)
        continue;
      for (var member = index; member >= 0; member = next[member])
        result.Add((functions[member], previous[member] >= 0));
    }
    return result;
  }

  private static bool ClosesCycle(int[] next, int source, int destination) {
    for (var member = destination; member >= 0; member = next[member])
      if (member == source)
        return true;
    return false;
  }
}
