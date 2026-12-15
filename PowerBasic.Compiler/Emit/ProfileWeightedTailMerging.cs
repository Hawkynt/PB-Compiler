namespace PowerBasic.Compiler.Emit;

/// <summary>A duplicate suffix and its earlier surviving instruction boundary.</summary>
internal readonly record struct TailMerge(int SurvivorBlockId, uint PrefixLength, uint SurvivorOffset);

/// <summary>O0399: trade a cold taken branch for duplicate machine-block bytes.</summary>
internal static class ProfileWeightedTailMerging {

  internal static PbuFile Run(PbuFile source, PostLinkProfile profile) {
    if (source.Foreign || source.Fragments.Count == 0)
      return source;

    var merges = new Dictionary<PostLinkBlockId, TailMerge>();
    var layouts = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
    foreach (var function in source.Fragments.GroupBy(fragment => fragment.Function, StringComparer.Ordinal)) {
      var blocks = function.OrderBy(fragment => fragment.Offset).ToArray();
      var weights = GetWeights(blocks, profile);
      var peak = weights.Values.DefaultIfEmpty().Max();
      if (peak == 0)
        continue;

      var survivors = new Dictionary<TailSignature, (int BlockId, uint Offset)>();
      foreach (var block in blocks) {
        if (!weights.TryGetValue(block.BlockId, out var heat) || heat > peak / 100)
          continue;
        var signatures = GetSignatures(source, block);
        var merged = false;
        foreach (var (prefix, signature) in signatures) {
          if (!survivors.TryGetValue(signature, out var survivor) || HasInteriorReference(source, block, prefix))
            continue;
          merges.Add(new(block.Function, block.BlockId), new(survivor.BlockId, prefix, survivor.Offset));
          merged = true;
          break; // longest eligible suffix first
        }
        // Never use a rewritten block as a survivor, even when its prefix was retained.
        if (!merged)
          foreach (var (prefix, signature) in signatures)
            survivors.TryAdd(signature, (block.BlockId, prefix));
      }
      if (blocks.Any(block => merges.ContainsKey(new(block.Function, block.BlockId))))
        layouts.Add(function.Key, blocks.Select(block => block.BlockId).ToArray());
    }

    if (merges.Count == 0)
      return source;
    // The existing rewriter checks retained branch ranges and remaps linker-visible offsets.
    // If an opaque reference prevents this optional optimization, keep the unit.
    try {
      var result = PostLinkLayoutRewriter.Rewrite(source, layouts, merges);
      return result.Code.Length < source.Code.Length ? result : source;
    } catch (LinkException) {
      return source;
    }
  }

  private static Dictionary<int, ulong> GetWeights(PbuFragment[] blocks, PostLinkProfile profile) {
    var result = new Dictionary<int, ulong>();
    foreach (var block in blocks) {
      var key = new PostLinkBlockId(block.Function, block.BlockId);
      if (profile.BlockCounts.TryGetValue(key, out var count))
        result.Add(block.BlockId, count);
    }
    var ids = blocks.Select(block => block.BlockId).ToHashSet();
    var incoming = new Dictionary<int, ulong>();
    var outgoing = new Dictionary<int, ulong>();
    foreach (var (edge, count) in profile.EdgeCounts) {
      Add(outgoing, edge.Source, count);
      Add(incoming, edge.Target, count);
    }
    foreach (var (id, count) in incoming)
      result[id] = Math.Max(result.GetValueOrDefault(id), count);
    foreach (var (id, count) in outgoing)
      result[id] = Math.Max(result.GetValueOrDefault(id), count);
    return result;

    void Add(Dictionary<int, ulong> counts, PostLinkBlockId key, ulong count) {
      if (key.Function != blocks[0].Function || !ids.Contains(key.BlockId))
        return;
      var previous = counts.GetValueOrDefault(key.BlockId);
      counts[key.BlockId] = ulong.MaxValue - previous < count ? ulong.MaxValue : previous + count;
    }
  }

  private sealed record TailSignature(string Bytes, string AbsoluteFixups, string RelativeFixups,
    PbuFragmentControlKind Control, int Target);

  private static List<(uint Prefix, TailSignature Signature)> GetSignatures(PbuFile source, PbuFragment block) {
    var result = new List<(uint Prefix, TailSignature Signature)>();
    if (block.BlockId == 0 || block.BodyLength <= 3 || block.BodyLength > block.Length
        || (ulong)block.Offset + block.Length > (ulong)source.Code.Length)
      return result;

    var body = source.Code.AsSpan((int)block.Offset, (int)block.BodyLength);
    if (block.Control == PbuFragmentControlKind.Preserve) {
      if (block.Successors.Count != 0 || block.BodyLength != block.Length
          || (body[^1] != 0xC3 && body[^3] != 0xC2))
        return result;
    } else if (block.Control != PbuFragmentControlKind.Unconditional
        || block.Successors.Count != 1 || block.PrimaryTargetBlockId != block.Successors[0]
        || block.PrimaryTargetBlockId == block.BlockId)
      return result;

    // Block starts and relocation-described instructions are known boundaries, unlike an
    // arbitrary matching byte suffix which might start in an immediate or a ModRM byte.
    var starts = new SortedSet<uint> { block.Offset };
    foreach (var fixup in source.RelativeFixups)
      if (IsCandidate(fixup.InstructionOffset))
        starts.Add(fixup.InstructionOffset);
    foreach (var fixup in source.Fixups)
      if (!fixup.InData && fixup.Kind == PbuFixupKind.ImportCall && fixup.Offset != 0
          && IsCandidate(fixup.Offset - 1) && source.Code[(int)fixup.Offset - 1] == 0xE8)
        starts.Add(fixup.Offset - 1);

    foreach (var start in starts)
      if (GetSignature(source, block, start) is { } signature)
        result.Add((start - block.Offset, signature));
    return result;

    bool IsCandidate(uint offset) => offset > block.Offset && offset - block.Offset < block.BodyLength - 3;
  }

  private static TailSignature? GetSignature(PbuFile source, PbuFragment block, uint start) {
    var length = block.BodyLength - (start - block.Offset);
    var body = source.Code.AsSpan((int)start, (int)length).ToArray();
    // Reject even a supposedly known boundary if another relocation straddles it.
    if (source.Fixups.Any(fixup => !fixup.InData && (ulong)fixup.Offset + 1 == start)
        || source.RelativeFixups.Any(fixup => fixup.InstructionOffset < start
          && (ulong)fixup.InstructionOffset + fixup.EncodedLength > start))
      return null;

    var absolute = source.Fixups.Where(fixup => !fixup.InData && InBlock(fixup.Offset))
      .OrderBy(fixup => fixup.Offset).ToArray();
    if (absolute.Any(fixup => (ulong)fixup.Offset + 2 > (ulong)block.Offset + block.BodyLength))
      return null;
    var relatives = source.RelativeFixups.Where(fixup => InBody(fixup.InstructionOffset))
      .OrderBy(fixup => fixup.InstructionOffset).ToArray();
    foreach (var fixup in relatives) {
      var operandLength = (fixup.Kind, fixup.EncodedLength) switch {
        (PbuRelativeFixupKind.Call or PbuRelativeFixupKind.Jump, 3) => 2,
        (PbuRelativeFixupKind.Jump or PbuRelativeFixupKind.Conditional, 2) => 1,
        (PbuRelativeFixupKind.Conditional, 4 or 5) => 2,
        _ => 0,
      };
      var offset = (int)(fixup.InstructionOffset - start);
      if (operandLength == 0 || offset + fixup.EncodedLength > body.Length)
        return null;
      body.AsSpan(offset + fixup.EncodedLength - operandLength, operandLength).Clear();
    }

    // Absolute operands retain their original addends; PC-relative displacements are normalized,
    // but their exact target, kind and encoding are still part of the congruence key.
    var absoluteKey = string.Join("|", absolute.Select(fixup => fixup with {
      Offset = fixup.Offset - start,
    }));
    var relativeKey = string.Join("|", relatives.Select(fixup => fixup with {
      InstructionOffset = fixup.InstructionOffset - start,
    }));
    return new(Convert.ToHexString(body), absoluteKey, relativeKey, block.Control, block.PrimaryTargetBlockId);

    bool InBlock(uint offset) => offset >= start && offset - block.Offset < block.Length;
    bool InBody(uint offset) => offset >= start && offset - block.Offset < block.BodyLength;
  }

  private static bool HasInteriorReference(PbuFile source, PbuFragment block, uint prefix) {
    if (source.Exports.Any(export => Inside(export.CodeOffset))
        || source.RelativeFixups.Any(fixup => Inside(fixup.TargetOffset)))
      return true;

    foreach (var fixup in source.Fixups) {
      if (fixup.Kind != PbuFixupKind.NearCode)
        continue;
      var image = fixup.InData ? source.Data : source.Code;
      if ((ulong)fixup.Offset + 2 > (ulong)image.Length)
        return true;
      var offset = (int)fixup.Offset;
      var target = (uint)(image[offset] | image[offset + 1] << 8);
      if (Inside(target))
        return true;
    }
    return false;

    // Whole-block sharing preserves the entry as a forwarding stub. A sub-block cut must not
    // remove any independently addressable instruction, including the first shared instruction.
    bool Inside(uint offset) => offset > block.Offset
      && offset - block.Offset >= prefix && offset - block.Offset < block.Length;
  }
}
