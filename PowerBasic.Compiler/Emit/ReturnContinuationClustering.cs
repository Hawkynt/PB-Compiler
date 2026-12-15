namespace PowerBasic.Compiler.Emit;

/// <summary>O0387: cluster observed return edges without changing the CALL/RET ABI.</summary>
public static class ReturnContinuationClustering {

  private sealed record ReturnSite(PbuFragment Exit, PbuFragment Caller, uint Continuation, ulong Count);

  public static PbuFile Run(PbuFile unit, PostLinkProfile profile) {
    ArgumentNullException.ThrowIfNull(unit);
    ArgumentNullException.ThrowIfNull(profile);
    if (unit.Foreign || profile.ReturnCounts.Count == 0 || unit.Fragments.Count < 3)
      return unit;

    if (unit.Fragments.Select(f => new PostLinkBlockId(f.Function, f.BlockId)).Distinct().Count()
        != unit.Fragments.Count)
      return unit;

    var runs = new List<List<PbuFragment>>();
    foreach (var fragment in unit.Fragments.OrderBy(f => f.Offset)) {
      var end = runs.Count == 0 ? 0UL : (ulong)runs[^1][^1].Offset + runs[^1][^1].Length;
      if (fragment.Length == 0 || fragment.BodyLength > fragment.Length || fragment.Offset < end
          || (ulong)fragment.Offset + fragment.Length > (ulong)unit.Code.Length)
        return unit;
      if (runs.Count == 0 || end != fragment.Offset)
        runs.Add([]);
      runs[^1].Add(fragment);
    }

    // The existing rewriter can only regenerate branches whose targets are in the same region.
    foreach (var run in runs) {
      var ids = run.Select(f => new PostLinkBlockId(f.Function, f.BlockId)).ToHashSet();
      if (run.Any(f => f.Successors.Any(id => !ids.Contains(new(f.Function, id)))
          || f.PrimaryTargetBlockId >= 0 && !ids.Contains(new(f.Function, f.PrimaryTargetBlockId))
          || f.SecondaryTargetBlockId >= 0 && !ids.Contains(new(f.Function, f.SecondaryTargetBlockId))))
        return unit;
    }

    var sites = ResolveSites(unit, profile);
    if (sites.Count == 0)
      return unit;

    var orders = runs.Select(run => Plan(run, sites)).ToArray();
    if (orders.Select((order, index) => order.SequenceEqual(runs[index])).All(same => same))
      return unit;

    // The existing rewriter operates on contiguous regions with local IDs. Give each covered run
    // a temporary ID space, then restore the stable function/block identities after relocation.
    try {
      var candidate = Rewrite(unit, runs, orders);
      var actual = ResolveSites(candidate, profile);
      return actual.Count == sites.Count && Score(actual) < Score(sites) ? candidate : unit;
    } catch (LinkException) {
      // A retained short transfer or a reference to replaced terminal bytes can forbid a move.
      // Decline the optional layout, rather than making an otherwise valid link fail.
      return unit;
    }
  }

  private static List<ReturnSite> ResolveSites(PbuFile unit, PostLinkProfile profile) {
    var byId = unit.Fragments.ToDictionary(f => new PostLinkBlockId(f.Function, f.BlockId));
    var calls = unit.RelativeFixups.Where(f => f.Kind == PbuRelativeFixupKind.Call)
      .OrderBy(f => f.InstructionOffset).ToArray();
    var sites = new List<ReturnSite>();
    foreach (var (edge, count) in profile.ReturnCounts) {
      if (count == 0 || edge.Exit.Function == edge.Caller.Function
          || !byId.TryGetValue(edge.Exit, out var exit)
          || !byId.TryGetValue(edge.Caller, out var caller)
          || !byId.TryGetValue(new(edge.Exit.Function, 0), out var entry)
          || exit.Control != PbuFragmentControlKind.Preserve || exit.Successors.Count != 0)
        continue;

      var end = (ulong)caller.Offset + caller.BodyLength;
      var call = calls.Where(f => f.InstructionOffset >= caller.Offset && f.InstructionOffset < end)
        .Skip(edge.CallOrdinal).FirstOrDefault();
      if (call is null || call.EncodedLength != 3 || call.TargetOffset != entry.Offset
          || (ulong)call.InstructionOffset + 3 >= end
          || (ulong)call.InstructionOffset + 3 >= (ulong)unit.Code.Length
          || unit.Code[(int)call.InstructionOffset] != 0xE8)
        continue;

      var offset = (int)call.InstructionOffset;
      var displacement = unchecked((short)(unit.Code[offset + 1] | unit.Code[offset + 2] << 8));
      var encodedTarget = unchecked((ushort)((long)call.InstructionOffset + 3 + displacement));
      if (encodedTarget != entry.Offset)
        continue;

      sites.Add(new(exit, caller, call.InstructionOffset + 3 - caller.Offset, count));
    }
    return sites;
  }

  private static IReadOnlyList<PbuFragment> Plan(List<PbuFragment> run, List<ReturnSite> allSites) {
    var members = run.ToHashSet();
    var sites = allSites.Where(site => members.Contains(site.Exit) && members.Contains(site.Caller)).ToArray();
    if (sites.Length == 0)
      return run;
    IReadOnlyList<PbuFragment> best = run;
    var bestScore = Score(sites, run);

    // Try both sides of each continuation, hottest first. Keep the start of the region pinned:
    // it may be reached from an opaque predecessor or be the executable entry.
    foreach (var site in sites.OrderByDescending(s => s.Count)
        .ThenBy(s => s.Exit.Offset).ThenBy(s => s.Caller.Offset).ThenBy(s => s.Continuation)) {
      if (site.Exit == run[0])
        continue;
      for (var after = 0; after <= 1; ++after) {
        var candidate = best.ToList();
        candidate.Remove(site.Exit);
        var index = candidate.IndexOf(site.Caller) + after;
        if (index == 0)
          continue;
        candidate.Insert(index, site.Exit);
        var score = Score(sites, candidate);
        if (score >= bestScore)
          continue;
        best = candidate;
        bestScore = score;
      }
    }
    return best;
  }

  private static UInt128 Score(IEnumerable<ReturnSite> sites, IReadOnlyList<PbuFragment>? order = null) {
    Dictionary<PbuFragment, long>? offsets = null;
    if (order is not null) {
      offsets = new(order.Count);
      var cursor = (long)order[0].Offset;
      foreach (var fragment in order) {
        offsets.Add(fragment, cursor);
        cursor += fragment.Length;
      }
    }

    UInt128 result = 0;
    foreach (var site in sites) {
      var exitEnd = (offsets?.GetValueOrDefault(site.Exit) ?? site.Exit.Offset) + site.Exit.Length;
      var continuation = (offsets?.GetValueOrDefault(site.Caller) ?? site.Caller.Offset) + site.Continuation;
      result += (UInt128)site.Count * (ulong)Math.Abs(exitEnd - continuation);
    }
    return result;
  }

  private static PbuFile Rewrite(PbuFile unit, List<List<PbuFragment>> runs,
      IReadOnlyList<PbuFragment>[] orders) {
    var temporary = new PbuFile {
      Name = unit.Name, Code = unit.Code, Data = unit.Data, CpuFlags = unit.CpuFlags,
      Foreign = unit.Foreign, BssSize = unit.BssSize,
    };
    temporary.Exports.AddRange(unit.Exports);
    temporary.Imports.AddRange(unit.Imports);
    temporary.Commons.AddRange(unit.Commons);
    temporary.Fixups.AddRange(unit.Fixups);
    temporary.RelativeFixups.AddRange(unit.RelativeFixups);

    var originals = new Dictionary<(string, int), PbuFragment>();
    var layouts = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
    for (var index = 0; index < runs.Count; ++index) {
      var run = runs[index];
      var name = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
      var ids = run.Select((fragment, id) => (fragment, id))
        .ToDictionary(item => new PostLinkBlockId(item.fragment.Function, item.fragment.BlockId), item => item.id);
      for (var id = 0; id < run.Count; ++id) {
        var fragment = run[id];
        int Map(int block) => block < 0 ? block : ids[new(fragment.Function, block)];
        originals.Add((name, id), fragment);
        temporary.Fragments.Add(fragment with {
          Function = name, BlockId = id,
          PrimaryTargetBlockId = Map(fragment.PrimaryTargetBlockId),
          SecondaryTargetBlockId = Map(fragment.SecondaryTargetBlockId),
          Successors = fragment.Successors.Select(Map).ToArray(),
        });
      }
      if (!orders[index].SequenceEqual(run))
        layouts.Add(name, orders[index].Select(f => ids[new(f.Function, f.BlockId)]).ToArray());
    }

    var rewritten = PostLinkLayoutRewriter.Rewrite(temporary, layouts);
    for (var index = 0; index < rewritten.Fragments.Count; ++index) {
      var fragment = rewritten.Fragments[index];
      var original = originals[(fragment.Function, fragment.BlockId)];
      rewritten.Fragments[index] = original with { Offset = fragment.Offset, Length = fragment.Length };
    }
    return rewritten;
  }
}
