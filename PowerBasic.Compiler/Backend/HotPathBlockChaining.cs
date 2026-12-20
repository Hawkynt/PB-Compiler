using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Backend;

/// <summary>O0364: entry-first weighted CFG chains, realized after register allocation.</summary>
public static class HotPathBlockChaining {
  /// <summary>
  /// Places the hot path and repairs displaced implicit edges. Counts describe current machine
  /// edges; incomplete or all-zero evidence falls back to static estimates.
  /// </summary>
  public static int Run(X86MachineFunction function,
      IReadOnlyDictionary<(string Source, string Target), ulong>? edgeCounts = null) {
    ArgumentNullException.ThrowIfNull(function);
    if (function.Blocks.Count < 2 || function.AllInstructions.Any(instruction =>
        instruction.Opcode is MOpcode.InlineAsm or MOpcode.JmpIndirect or MOpcode.JmpIndexed
        || instruction.Operands.Any(operand => operand is MOperand.BlockOffset)))
      return 0;

    var original = function.Blocks.ToArray();
    var blocks = new Dictionary<string, MBlock>(StringComparer.Ordinal);
    foreach (var block in original)
      if (!blocks.TryAdd(block.Label, block))
        return 0;
    var fallthroughs = CollectFallthroughs(original, blocks);
    if (fallthroughs is null)
      return 0;

    var reachable = ReachableFrom(blocks, original[0].Label);
    var edges = original.Where(block => reachable.Contains(block.Label))
      .SelectMany(block => block.Successors.Distinct(StringComparer.Ordinal)
        .Select(target => (Source: block.Label, Target: target))).ToArray();
    var weights = Weights(blocks, edges, edgeCounts);
    var order = Chain(original, blocks, reachable, weights);
    if (Score(order, weights) <= Score(original, weights))
      return 0;

    // Selection may already have removed a jump. Reintroduce it only if its implicit destination
    // actually moves away; the normal cleanup can then invert a conditional or remove a new JMP.
    for (var i = 0; i < order.Count; ++i) {
      var block = order[i];
      if (fallthroughs.TryGetValue(block.Label, out var target)
          && (i + 1 == order.Count || order[i + 1].Label != target))
        block.Instructions.Add(new MInstr(MOpcode.Jmp, [new MOperand.LabelRef(target)], MInstrEffect.None));
    }

    var changed = original.Where((block, index) => !ReferenceEquals(block, order[index])).Count();
    function.Blocks.Clear();
    function.Blocks.AddRange(order);
    MachineBranchCleanup.StraightenBranches(function);
    return changed;
  }

  /// <summary>Resolves only surviving, directly corresponding IR edges; never guesses split-edge counts.</summary>
  internal static IReadOnlyDictionary<(string Source, string Target), ulong>? ResolveProfile(IrFunction? source) {
    if (source?.Module?.Profile is not { } profile)
      return null;
    var counts = new Dictionary<(string Source, string Target), ulong>();
    foreach (var block in source.Blocks) {
      if (block.ProfileId is not { } from)
        continue;
      foreach (var target in block.Successors)
        if (target.ProfileId is { } to
            && profile.EdgeCounts.TryGetValue(new IrProfileEdgeKey(source.Name, from, to), out var count))
          counts[(block.Label, target.Label)] = count;
    }
    return counts;
  }

  private static Dictionary<string, string>? CollectFallthroughs(MBlock[] original,
      Dictionary<string, MBlock> blocks) {
    var fallthroughs = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < original.Length; ++i) {
      var block = original[i];
      var targets = new HashSet<string>(StringComparer.Ordinal);
      foreach (var instruction in block.Instructions) {
        if (instruction.Opcode is not (MOpcode.Jmp or MOpcode.Jcc))
          continue;
        if (instruction.Operands is not [MOperand.LabelRef target] || !blocks.ContainsKey(target.Name))
          return null;
        targets.Add(target.Name);
      }
      if (MachineBranchCleanup.FallsThrough(block)) {
        if (i + 1 == original.Length)
          return null;
        var target = original[i + 1].Label;
        fallthroughs.Add(block.Label, target);
        targets.Add(target);
      }
      if (!targets.SetEquals(block.Successors))
        return null;
    }
    return fallthroughs;
  }

  private static Dictionary<(string Source, string Target), ulong> Weights(Dictionary<string, MBlock> blocks,
      (string Source, string Target)[] edges, IReadOnlyDictionary<(string Source, string Target), ulong>? counts) {
    if (counts is not null && edges.All(counts.ContainsKey) && edges.Any(edge => counts[edge] > 0))
      return edges.ToDictionary(edge => edge, edge => counts[edge]);

    // A branch staying in a cycle is more likely than one leaving it. Equal evidence stays tied;
    // no assumption about the source's branch sense or block numbering is needed.
    // Across the edge, the target leads back to the source exactly when the two share a component:
    // one pass over the graph instead of a walk per branch edge.
    var weights = new Dictionary<(string Source, string Target), ulong>();
    var cycles = new GraphComponents<string>(blocks.Keys, label => blocks[label].Successors, StringComparer.Ordinal);
    foreach (var group in edges.GroupBy(edge => edge.Source)) {
      var outgoing = group.ToArray();
      foreach (var edge in outgoing)
        weights[edge] = outgoing.Length > 1
          && (edge.Target == edge.Source || cycles.SameComponent(edge.Target, edge.Source)) ? 2UL : 1UL;
    }
    return weights;
  }

  private static HashSet<string> ReachableFrom(Dictionary<string, MBlock> blocks, string entry) {
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var pending = new Queue<string>([entry]);
    while (pending.TryDequeue(out var label)) {
      if (!seen.Add(label))
        continue;
      foreach (var successor in blocks[label].Successors)
        if (!seen.Contains(successor))
          pending.Enqueue(successor);
    }
    return seen;
  }

  private static List<MBlock> Chain(MBlock[] original, Dictionary<string, MBlock> blocks,
      HashSet<string> reachable, Dictionary<(string Source, string Target), ulong> weights) {
    var incoming = new Dictionary<string, UInt128>(StringComparer.Ordinal);
    var outgoing = new Dictionary<string, UInt128>(StringComparer.Ordinal);
    foreach (var (edge, count) in weights) {
      incoming[edge.Target] = incoming.GetValueOrDefault(edge.Target) + count;
      outgoing[edge.Source] = outgoing.GetValueOrDefault(edge.Source) + count;
    }
    UInt128 Heat(string label) {
      var from = outgoing.GetValueOrDefault(label);
      var to = incoming.GetValueOrDefault(label);
      return from > to ? from : to;
    }

    var indices = original.Select((block, index) => (block.Label, index))
      .ToDictionary(item => item.Label, item => item.index, StringComparer.Ordinal);
    var seeds = new Queue<string>(original.Where(block => reachable.Contains(block.Label))
      .OrderByDescending(block => Heat(block.Label)).Select(block => block.Label));
    var remaining = new HashSet<string>(reachable, StringComparer.Ordinal);
    var order = new List<MBlock>(original.Length);
    var current = original[0].Label;
    while (remaining.Count > 0) {
      remaining.Remove(current);
      order.Add(blocks[current]);
      if (remaining.Count == 0)
        break;
      var next = blocks[current].Successors
        .Where(target => remaining.Contains(target) && weights.GetValueOrDefault((current, target)) > 0)
        .OrderByDescending(target => weights[(current, target)]).ThenBy(target => indices[target])
        .FirstOrDefault();
      if (next is not null) {
        current = next;
        continue;
      }
      do {
        current = seeds.Dequeue();
      } while (!remaining.Contains(current));
    }
    order.AddRange(original.Where(block => !reachable.Contains(block.Label)));
    return order;
  }

  private static UInt128 Score(IReadOnlyList<MBlock> order,
      Dictionary<(string Source, string Target), ulong> weights) {
    UInt128 score = 0;
    for (var i = 1; i < order.Count; ++i)
      score += weights.GetValueOrDefault((order[i - 1].Label, order[i].Label));
    return score;
  }
}
