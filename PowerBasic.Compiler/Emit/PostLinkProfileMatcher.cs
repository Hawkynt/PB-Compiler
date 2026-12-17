using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Emit;

/// <summary>O0404: matches sampled observations to current PBU fragment identities before layout.</summary>
internal static class PostLinkProfileMatcher {

  internal static IReadOnlyDictionary<string, string> CaptureStructure(IEnumerable<PbuFile> units) {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    var ambiguous = new HashSet<string>(StringComparer.Ordinal);
    foreach (var unit in units) {
      if (unit.Fragments.Count == 0)
        continue;
      var code = NormalizeCode(unit);
      foreach (var function in unit.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
        if (ambiguous.Contains(function.Key))
          continue;
        var blocks = function.OrderBy(fragment => fragment.BlockId).ToArray();
        if (result.ContainsKey(function.Key)
            || blocks.Select(block => block.BlockId).Distinct().Count() != blocks.Length
            || blocks.Any(block => block.Offset > (uint)code.Length
                || block.BodyLength > (uint)code.Length - block.Offset)) {
          result.Remove(function.Key);
          ambiguous.Add(function.Key);
          continue;
        }
        result.Add(function.Key, Fingerprint(unit, blocks, code));
      }
    }
    return result;
  }

  private static byte[] NormalizeCode(PbuFile unit) {
    var code = (byte[])unit.Code.Clone();
    foreach (var fixup in unit.Fixups)
      if (!fixup.InData && fixup.Offset <= (uint)code.Length && 2u <= (uint)code.Length - fixup.Offset)
        code.AsSpan((int)fixup.Offset, 2).Clear();
    foreach (var relative in unit.RelativeFixups)
      if (relative.InstructionOffset <= (uint)code.Length
          && relative.EncodedLength <= (uint)code.Length - relative.InstructionOffset)
        code.AsSpan((int)relative.InstructionOffset, relative.EncodedLength).Clear();
    return code;
  }

  private static string Fingerprint(PbuFile unit, PbuFragment[] blocks, byte[] code)
    => ProfileStructure.Fingerprint(new {
      Unit = unit.Name,
      unit.CpuFlags,
      Blocks = blocks.Select(block => new {
        block.BlockId,
        block.BodyLength,
        block.Control,
        block.PrimaryTargetBlockId,
        block.SecondaryTargetBlockId,
        block.Condition,
        Successors = block.Successors.Distinct().Order().ToArray(),
        Body = Convert.ToBase64String(code, (int)block.Offset, (int)block.BodyLength),
        Relatives = unit.RelativeFixups.Where(fixup => InBody(block, fixup.InstructionOffset))
          .OrderBy(fixup => fixup.InstructionOffset).Select(fixup => new {
            Offset = fixup.InstructionOffset - block.Offset,
            fixup.EncodedLength, fixup.Kind, fixup.Condition,
            TargetBlock = blocks.FirstOrDefault(target => fixup.TargetOffset >= target.Offset
              && fixup.TargetOffset - target.Offset < target.Length)?.BlockId,
          }).ToArray(),
        Fixups = unit.Fixups.Where(fixup => !fixup.InData && InBody(block, fixup.Offset))
          .OrderBy(fixup => fixup.Offset).Select(fixup => new {
            Offset = fixup.Offset - block.Offset,
            fixup.Kind,
            Import = fixup.Kind is PbuFixupKind.ImportCall or PbuFixupKind.ImportOffset
                && fixup.Target < unit.Imports.Count ? unit.Imports[fixup.Target].Name : null,
          }).ToArray(),
      }).ToArray(),
    });

  private static bool InBody(PbuFragment fragment, uint offset)
    => offset >= fragment.Offset && offset - fragment.Offset < fragment.BodyLength;

  internal static PostLinkProfile Match(PostLinkProfile previous, IEnumerable<PbuFile> units,
      IReadOnlyDictionary<string, string> structure, out ProfileMatchReport report) {
    var blocks = new HashSet<PostLinkBlockId>();
    var edges = new HashSet<PostLinkEdgeId>();
    var totalBlocks = 0;
    foreach (var function in units.SelectMany(unit => unit.Fragments)
        .GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      var fragments = function.ToArray();
      totalBlocks += fragments.Length;
      if (!ProfileStructure.Matches(previous.Structure, structure, function.Key))
        continue;
      var ids = fragments.Select(fragment => fragment.BlockId).ToHashSet();
      foreach (var fragment in fragments) {
        var source = new PostLinkBlockId(function.Key, fragment.BlockId);
        blocks.Add(source);
        foreach (var target in fragment.Successors)
          if (ids.Contains(target))
            edges.Add(new(source, new(function.Key, target)));
      }
    }
    // Measured cross-procedure (O0389 call) edges survive when both matched endpoints still exist;
    // O0389 itself re-validates the CALL site.
    var result = previous.WithMatchedObservations(structure, blocks.Contains,
      edge => edges.Contains(edge) || edge.Source.Function != edge.Target.Function
        && blocks.Contains(edge.Source) && blocks.Contains(edge.Target));
    report = new(result.BlockCounts.Count, previous.BlockCounts.Count - result.BlockCounts.Count,
      result.EdgeCounts.Count, previous.EdgeCounts.Count - result.EdgeCounts.Count,
      0, 0, totalBlocks - result.BlockCounts.Count);
    return result;
  }
}
