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
    var period = (uint)(cache.Size / cache.Associativity);
    foreach (var unit in units) {
      var chosen = unit;
      if (!unit.Foreign && budget >= cache.LineSize) {
        var staged = new HashSet<uint>(entries);
        var padding = Plan(unit, profile, staged, codeBase, period, cache.Associativity, cache.LineSize, budget);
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
      HashSet<uint> entries, uint codeBase, uint period, int ways, int lineSize, long budget) {
    var padding = new Dictionary<string, int>(StringComparer.Ordinal);
    var growth = 0u;
    foreach (var entry in HotEntries(unit, profile)) {
      var offset = codeBase + entry.Offset + growth;
      if (entries.Contains(offset))
        continue;

      // Equal residues identify distinct lines guaranteed to share a set
      // regardless of the eventual DOS load address. Do not equate two
      // colliding lines with thrashing on a multi-way cache.
      var shifted = offset + (uint)lineSize;
      if (offset != 0 && budget >= lineSize
          && CountCongruent(entries, offset, period) >= ways
          && CountCongruent(entries, shifted, period) < ways) {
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

  private static int CountCongruent(HashSet<uint> entries, uint offset, uint period)
    => entries.Count(entry => entry % period == offset % period);

  private static long Align(int length) => ((long)length + 1) & ~1L;
}
