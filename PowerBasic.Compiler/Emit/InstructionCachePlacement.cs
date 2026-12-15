using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Emit;

/// <summary>O0377: conservative hot-entry cache placement after profile-guided clustering.</summary>
internal static class InstructionCachePlacement {

  internal static List<PbuFile> Apply(List<PbuFile> units, PostLinkProfile profile, TargetCost target) {
    if (target.InstructionCache is not { } cache)
      return units;

    // Reserve room against the original linked size, including each unit's
    // word alignment. A cache line is even, so padding cannot change that rounding.
    var budget = 65536L - units.Sum(unit =>
      Align(unit.Code.Length) + Align(unit.Data.Length) + unit.BssSize);
    if (budget < cache.LineSize)
      return units;

    var result = new List<PbuFile>(units.Count);
    var entries = new HashSet<uint>();
    var codeBase = 0u;
    var setCount = (uint)(cache.Size / cache.Associativity / cache.LineSize);
    foreach (var unit in units) {
      var chosen = unit;
      if (!unit.Foreign && budget >= cache.LineSize) {
        var staged = new HashSet<uint>(entries);
        var padding = Plan(unit, profile, staged, codeBase, setCount, cache.Associativity, cache.LineSize, budget);
        if (padding.Count != 0) {
          try {
            chosen = PostLinkLayoutRewriter.Rewrite(unit, new Dictionary<string, IReadOnlyList<int>>(), padding);
            budget -= chosen.Code.Length - unit.Code.Length;
          } catch (LinkException) {
            // A retained short branch or non-remappable address can make an
            // optional placement illegal. The original clustered unit is intact.
          }
        }
      }

      if (!chosen.Foreign)
        foreach (var entry in HotEntries(chosen, profile))
          entries.Add(codeBase + entry.Offset);
      result.Add(chosen);
      codeBase += (uint)Align(chosen.Code.Length);
    }
    return result;
  }

  private static Dictionary<string, int> Plan(PbuFile unit, PostLinkProfile profile,
      HashSet<uint> entries, uint codeBase, uint setCount, int ways, int lineSize, long budget) {
    var padding = new Dictionary<string, int>(StringComparer.Ordinal);
    var growth = 0u;
    foreach (var entry in HotEntries(unit, profile)) {
      var offset = codeBase + entry.Offset + growth;
      if (entries.Contains(offset))
        continue;

      var shifted = offset + (uint)lineSize;
      if (offset != 0 && budget >= lineSize
          && CanRelieveConflict(entries, offset, shifted, setCount, ways, (uint)lineSize)) {
        padding.Add(entry.Function, lineSize);
        budget -= lineSize;
        growth += (uint)lineSize;
        offset = shifted;
      }
      entries.Add(offset);
    }
    return padding;
  }

  private static IEnumerable<PbuFragment> HotEntries(PbuFile unit, PostLinkProfile profile)
    => unit.Fragments.Where(fragment => fragment.BlockId == 0 && fragment.Length != 0
        && profile.BlockCounts.GetValueOrDefault(new(fragment.Function, 0)) != 0)
      .OrderBy(fragment => fragment.Offset);

  private static bool CanRelieveConflict(HashSet<uint> entries, uint offset, uint shifted,
      uint setCount, int ways, uint lineSize) {
    // DOS loads at a paragraph boundary. Whole-line changes to the base
    // rotate all sets equally; only the phase within a line matters.
    for (var phase = 0u; phase < lineSize; phase += 16) {
      var source = (offset + phase) / lineSize;
      var destination = (shifted + phase) / lineSize;
      var sourceLines = CountSetLines(entries, source, phase, setCount, lineSize);
      if (sourceLines.Count < ways || sourceLines.Contains(source))
        return false;

      var destinationLines = CountSetLines(entries, destination, phase, setCount, lineSize);
      destinationLines.Add(destination);
      if (destinationLines.Count > ways)
        return false;
    }
    return true;
  }

  private static HashSet<uint> CountSetLines(HashSet<uint> entries, uint candidateLine,
      uint phase, uint setCount, uint lineSize) {
    var lines = new HashSet<uint>();
    foreach (var entry in entries) {
      var line = (entry + phase) / lineSize;
      if (line % setCount == candidateLine % setCount)
        lines.Add(line);
    }
    return lines;
  }

  private static long Align(int length) => ((long)length + 1) & ~1L;
}
