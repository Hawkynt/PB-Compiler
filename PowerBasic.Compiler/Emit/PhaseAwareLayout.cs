namespace PowerBasic.Compiler.Emit;

internal sealed record PostLinkPhaseWindow(string Name, ulong Weight, IReadOnlySet<PostLinkBlockId> Blocks);

/// <summary>O0373 — deterministic weighted phase working-set placement for movable fragments.</summary>
internal static class PhaseAwareLayout {

  private const ulong _PAGE_SIZE = 4096;

  public static bool TryPlan(string function, PbuFragment[] fragments,
      IReadOnlyDictionary<int, PbuFragment> byId, IEnumerable<PostLinkPhaseWindow> phases,
      out IReadOnlyList<int>? order) {
    order = null;
    var active = phases
      .Select(phase => new FunctionPhase(phase.Name, phase.Weight, phase.Blocks
        .Where(block => string.Equals(block.Function, function, StringComparison.Ordinal))
        .Select(block => block.BlockId).ToHashSet()))
      .Where(phase => phase.Blocks.Count != 0)
      .OrderByDescending(phase => phase.Weight)
      .ThenBy(phase => phase.Name, StringComparer.Ordinal).ToArray();
    if (active.Length == 0)
      return false;
    foreach (var phase in active)
      foreach (var block in phase.Blocks)
        if (!byId.ContainsKey(block))
          throw new LinkException($"stale post-link phase block {function}#{block} in phase {phase.Name}");

    var original = fragments.Select(fragment => fragment.BlockId).ToArray();
    var best = Score(original, byId, active);
    // Trying every phase as the first group lets overlapping hot sets compete under the same objective.
    foreach (var first in active) {
      var candidate = BuildCandidate(original, active, first);
      var score = Score(candidate, byId, active);
      if (score >= best)
        continue;
      best = score;
      order = candidate;
    }
    return true;
  }

  private static List<int> BuildCandidate(int[] original, FunctionPhase[] phases, FunctionPhase first) {
    var order = new List<int>(original.Length) { 0 };
    var placed = new HashSet<int> { 0 };
    Append(first);
    foreach (var phase in phases)
      if (!ReferenceEquals(first, phase))
        Append(phase);
    foreach (var block in original)
      if (placed.Add(block))
        order.Add(block);
    return order;

    void Append(FunctionPhase phase) {
      foreach (var block in original)
        if (phase.Blocks.Contains(block) && placed.Add(block))
          order.Add(block);
    }
  }

  private static UInt128 Score(IReadOnlyList<int> order, IReadOnlyDictionary<int, PbuFragment> byId,
      FunctionPhase[] phases) {
    UInt128 score = 0;
    foreach (var phase in phases) {
      ulong offset = 0;
      ulong pages = 0;
      ulong nextUntouchedPage = 0;
      foreach (var block in order) {
        var length = byId[block].Length;
        if (length != 0 && phase.Blocks.Contains(block)) {
          var first = Math.Max(offset / _PAGE_SIZE, nextUntouchedPage);
          var end = (offset + length - 1) / _PAGE_SIZE + 1;
          if (end > first)
            pages += end - first;
          nextUntouchedPage = end;
        }
        offset += length;
      }
      score += (UInt128)phase.Weight * pages;
    }
    return score;
  }

  private sealed record FunctionPhase(string Name, ulong Weight, HashSet<int> Blocks);
}
