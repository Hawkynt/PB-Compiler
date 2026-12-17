namespace PowerBasic.Compiler.Emit;

public static partial class PostLinkLayoutRewriter {

  private const ulong _MINIMUM_TARGET_COUNT = 32;

  /// <summary>
  /// O0398: insert unreachable NOP padding at hot jump destinations after branch relaxation.
  /// The final code base is included because a unit need not start on a fetch boundary.
  /// </summary>
  internal static PbuFile AlignBranchTargets(PbuFile source, PostLinkProfile profile, uint codeBase, int alignment) {
    if (alignment <= 1 || source.Foreign || source.Fragments.Count < 2)
      return source;

    var sites = FindAlignmentSites(source, profile);
    if (sites.Count == 0)
      return source;

    var output = new List<byte>(source.Code.Length);
    var map = new OffsetMap((uint)source.Code.Length);
    var cursor = 0u;
    var padding = 0;
    foreach (var site in sites) {
      CopyOpaque(source.Code, cursor, site - cursor, output, map);
      var remainder = (int)((codeBase + (uint)output.Count) % (uint)alignment);
      var pad = (alignment - remainder) % alignment;
      for (var index = 0; index < pad; ++index)
        output.Add(0x90);
      padding += pad;
      map.AddPoint(site, (uint)output.Count);
      cursor = site;
    }
    if (padding == 0)
      return source;

    CopyOpaque(source.Code, cursor, (uint)source.Code.Length - cursor, output, map);
    map.SetNewEnd((uint)output.Count);
    if (output.Count > 0x10000)
      return source;

    var fragments = source.Fragments.ToDictionary(fragment => (fragment.Function, fragment.BlockId),
      fragment => fragment with { Offset = map.Map(fragment.Offset, "aligned fragment") });
    try {
      return RemapImage(source, output.ToArray(), map, fragments, [], []);
    } catch (LinkException) {
      // A retained short branch may cross a newly inserted gap; alignment is optional.
      // No source bytes or fixups have been mutated, so the previously valid image still works.
      return source;
    }
  }

  private static void CopyOpaque(byte[] source, uint oldStart, uint length, List<byte> output, OffsetMap map) {
    if (length == 0)
      return;
    var newStart = checked((uint)output.Count);
    output.AddRange(source.AsSpan(checked((int)oldStart), checked((int)length)).ToArray());
    map.AddSpan(oldStart, length, newStart);
  }

  private static SortedSet<uint> FindAlignmentSites(PbuFile source, PostLinkProfile profile) {
    var sites = new SortedSet<uint>();
    var jumpsEndingAt = source.RelativeFixups
      .Where(fixup => fixup.Kind == PbuRelativeFixupKind.Jump)
      .Select(fixup => fixup.InstructionOffset + fixup.EncodedLength)
      .ToHashSet();

    foreach (var function in source.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      var blocks = function.OrderBy(fragment => fragment.Offset).ToArray();
      var incoming = CountIncomingEdges(blocks, profile);
      if (incoming.Count == 0)
        continue;
      var hottest = incoming.Values.Max();
      var threshold = Math.Max(_MINIMUM_TARGET_COUNT, hottest / 8 + (hottest % 8 == 0 ? 0UL : 1UL));

      for (var index = 1; index < blocks.Length; ++index) {
        var target = blocks[index];
        var previous = blocks[index - 1];
        if (target.BlockId == 0 || target.Offset >= source.Code.Length
            || previous.Offset + previous.Length != target.Offset
            || incoming.GetValueOrDefault(target.BlockId) < threshold)
          continue;

        // A reconstructed/direct JMP is proof even if it jumps to the physically next block.
        // Preserve with more than two successors is the fragment contract for indexed dispatch:
        // the complete terminal bytes (including its jump table) are retained and cannot fall through.
        if (jumpsEndingAt.Contains(target.Offset)
            || previous.Control == PbuFragmentControlKind.Preserve && previous.Successors.Count > 2)
          sites.Add(target.Offset);
      }
    }
    return sites;
  }

  private static Dictionary<int, ulong> CountIncomingEdges(IReadOnlyList<PbuFragment> blocks, PostLinkProfile profile) {
    var incoming = new Dictionary<int, ulong>();
    foreach (var block in blocks)
      foreach (var target in block.Successors.Distinct()) {
        var edge = new PostLinkEdgeId(new(block.Function, block.BlockId), new(block.Function, target));
        var count = profile.EdgeCounts.GetValueOrDefault(edge);
        var previous = incoming.GetValueOrDefault(target);
        incoming[target] = ulong.MaxValue - previous < count ? ulong.MaxValue : previous + count;
      }
    return incoming;
  }
}
