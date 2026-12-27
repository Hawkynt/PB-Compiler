using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.CodeGen;

/// <summary>
/// pb36 runtime trimming (docs/PB36-OPTIMIZER.md P1/P2/P4): a one-time probe emission of
/// the FULL runtime maps every named runtime label to the section providing it
/// and every section to the labels it references; a reachability closure from
/// the labels the user program actually references then selects the minimal
/// section set. The probe is derived from the genuine emission, so the
/// dependency graph can never drift from the real runtime.
/// </summary>
internal static class RuntimeTrimmer {

  /// <summary>One runtime code/data section and the foreign labels its bytes reference.</summary>
  internal sealed record Section(string Name, IReadOnlySet<string> Needs);

  internal sealed record Analysis(
    IReadOnlyList<Section> Sections,
    IReadOnlyDictionary<string, string> ProviderOf,
    IReadOnlySet<string> EntryNeeds) {

    /// <summary>Orders the surviving procedure sections by static, symmetric label affinity (O0395).</summary>
    internal IReadOnlyList<string> OrderProcedures(IEnumerable<string> procedureNames) {
      var names = procedureNames.ToArray();
      if (names.Length < 2)
        return names;

      var indices = names.Select((name, index) => (name, index))
        .ToDictionary(item => item.name, item => item.index, StringComparer.OrdinalIgnoreCase);
      var affinity = new int[names.Length, names.Length];
      foreach (var section in this.Sections) {
        if (!indices.TryGetValue(section.Name, out var from))
          continue;
        foreach (var label in section.Needs)
          if (this.ProviderOf.TryGetValue(label, out var provider)
              && indices.TryGetValue(provider, out var to) && from != to) {
            ++affinity[from, to];
            ++affinity[to, from];
          }
      }

      var order = Cluster(affinity, names.Length);
      // Static affinity is a proxy, not a profile. Do not disturb an equally good layout.
      var original = Enumerable.Range(0, names.Length).ToArray();
      return Score(order, affinity) > Score(original, affinity)
        ? order.Select(index => names[index]).ToArray()
        : names;
    }

    private static int[] Cluster(int[,] affinity, int count) {
      var edges = new List<(int Left, int Right, int Weight)>();
      for (var left = 0; left < count; ++left)
        for (var right = left + 1; right < count; ++right)
          if (affinity[left, right] > 0)
            edges.Add((left, right, affinity[left, right]));

      // Each section starts in its own chain. Join only endpoints, so a stronger
      // already-selected adjacency is never broken by a weaker edge.
      var chains = Enumerable.Range(0, count).Select(index => new List<int> { index }).ToArray();
      foreach (var (left, right, _) in edges.OrderByDescending(edge => edge.Weight)
          .ThenBy(edge => edge.Left).ThenBy(edge => edge.Right)) {
        var a = chains[left];
        var b = chains[right];
        if (ReferenceEquals(a, b) || !IsEndpoint(a, left) || !IsEndpoint(b, right))
          continue;
        if (a[0] == left)
          a.Reverse();
        if (b[^1] == right)
          b.Reverse();
        a.AddRange(b);
        foreach (var index in b)
          chains[index] = a;
      }

      return chains.Distinct().OrderBy(chain => chain.Min()).SelectMany(chain => chain).ToArray();
    }

    private static bool IsEndpoint(List<int> chain, int index) => chain[0] == index || chain[^1] == index;

    private static int Score(IReadOnlyList<int> order, int[,] affinity) {
      var score = 0;
      for (var i = 1; i < order.Count; ++i)
        score += affinity[order[i - 1], order[i]];
      return score;
    }

    /// <summary>Closes <paramref name="seedLabels"/> (plus the entry stub's needs) over the section graph.</summary>
    internal HashSet<string> CloseOver(IEnumerable<string> seedLabels) {
      var byName = this.Sections.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
      var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      var pending = new Stack<string>();
      foreach (var label in seedLabels.Concat(this.EntryNeeds))
        pending.Push(label);

      while (pending.Count > 0) {
        var label = pending.Pop();
        if (!seen.Add(label))
          continue;
        if (!this.ProviderOf.TryGetValue(label, out var sectionName))
          continue; // user/codegen label - bound outside the runtime
        if (!needed.Add(sectionName))
          continue;
        foreach (var need in byName[sectionName].Needs)
          pending.Push(need);
      }
      return needed;
    }
  }

  private static readonly Lazy<Analysis> _instance = new(Analyze);

  /// <summary>The cached probe analysis (the runtime is static, so one probe serves the process).</summary>
  internal static Analysis Instance => _instance.Value;

  private static Analysis Analyze() {
    var asm = new Assembler();
    // Analyze the optimized runtime, which has the *superset* of runtime
    // section references. Otherwise an optimized-only cross-section CALL
    // (e.g. PAINT -> rt_linefill for planar scanlines) is invisible to the
    // default unoptimized probe and leaves a dangling link-time symbol.
    var rt = new DosRuntime { EnableTargetOptimizations = true, EnableArena = true, EmitInPlaceValue = true };
    var boundaries = new List<(string Name, int Start, int End)>();

    var entryStart = asm.Position;
    rt.EmitEntry(asm, asm.DefineLabel());
    boundaries.Add(("<entry>", entryStart, asm.Position));

    rt.EmitProcedures(asm, onSection: (name, start, end) => boundaries.Add((name, start, end)));

    var constStart = asm.Position;
    rt.EmitConstants(asm);
    boundaries.Add(("consts", constStart, asm.Position));

    rt.EmitData(asm, onSection: (name, start, end) => boundaries.Add((name, start, end)));

    // provider map: every bound REGISTERED label belongs to the section containing it
    var providerOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    // (a constant label is a count, not a place: its "position" lies in no section)
    foreach (var label in asm.KnownNamedLabels.Where(l => l.IsBound && !l.IsConstant))
      foreach (var (name, start, end) in boundaries)
        if (name != "<entry>" && label.Position >= start && label.Position < end) {
          providerOf[label.Name!] = name;
          break;
        }

    // per-section needs: named targets referenced in the range but provided elsewhere
    var references = asm.LabelReferences().Where(r => r.Target.Name != null).ToList();
    var sections = new List<Section>();
    IReadOnlySet<string> entryNeeds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var (name, start, end) in boundaries) {
      var needs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var (position, target) in references)
        if (position >= start && position < end
            && providerOf.TryGetValue(target.Name!, out var provider)
            && !provider.Equals(name, StringComparison.OrdinalIgnoreCase))
          needs.Add(target.Name!);

      if (name == "<entry>")
        entryNeeds = needs;
      else
        sections.Add(new(name, needs));
    }

    return new(sections, providerOf, entryNeeds);
  }
}
