using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Profiling;
namespace PowerBasic.Compiler.Emit;

/// <summary>One linked artifact ready for the MZ writer.</summary>
public sealed record LinkedImage(byte[] Code, byte[] Data, uint BssSize, IReadOnlyList<int> SegmentRelocationSites, IReadOnlyDictionary<string, uint> ResolvedExports) {
  /// <summary>Final address map for every fragment-aware machine block in <see cref="Code"/>.</summary>
  public IReadOnlyList<LinkedFragment> Fragments { get; init; } = [];

  /// <summary>Per-function weighted fall-through objective for links supplied with a profile.</summary>
  public IReadOnlyList<PostLinkFallThroughStatistics> WeightedFallThrough { get; init; } = [];
  /// <summary>Per-workload page counts when O0403 is enabled.</summary>
  public ScenarioLayoutReport? ScenarioLayout { get; init; }

  internal IReadOnlyDictionary<string, string>? ProfileStructure { get; init; }
  public IReadOnlyList<PbuRelativeFixup> RelativeFixups { get; init; } = [];
  public IReadOnlyList<(uint Offset, uint Length)> KnownPadding { get; init; } = [];
}

/// <summary>Raised when symbol resolution fails or signatures mismatch.</summary>
public sealed class LinkException(string message) : Exception(message);

/// <summary>
/// Resolves a main image's imports against explicitly linked units and
/// libraries (docs/FORMATS.md "Linking model"): units link unconditionally,
/// libraries contribute only units that satisfy unresolved imports; signature
/// hashes must match; everything is laid out into one combined code+data image.
/// </summary>
public sealed class Linker {

  private readonly List<PbuFile> _mandatoryUnits = [];
  private readonly List<PblFile> _libraries = [];
  private readonly List<Omf.OmfLibrary> _omfLibraries = [];
  private PostLinkProfile? _postLinkProfile;
  private int _branchTargetAlignment = 1;
  private bool _clusterFunctions;
  private Ir.Profiling.IrProfile? _callProfile;
  private TargetCost? _instructionCacheTarget;
  private ScenarioLayoutProfile? _scenarioLayoutProfile;
  private uint _scenarioPageSize;
  private bool _crtSupportPulled;

  /// <summary>Optional page geometry for O0374; null retains ordinary DOS code layout.</summary>
  public PostLinkPageModel? PostLinkPageModel { get; set; }

  /// <summary>Staleness report for the last cross-build profile ingestion, if any.</summary>
  public ProfileMatchReport? ProfileMatchReport { get; private set; }

  public void AddUnit(PbuFile unit) => this._mandatoryUnits.Add(unit);
  public void AddLibrary(PblFile library) => this._libraries.Add(library);

  /// <summary>Adds a foreign OMF .LIB for lazy, dictionary-driven selective extraction (only referenced members are pulled).</summary>
  public void AddOmfLibrary(Omf.OmfLibrary library) => this._omfLibraries.Add(library);

  /// <summary>
  /// Supplies stable block/edge counts from a previous linked image. Once the participating unit set
  /// is known, O0276/O0375 plan and apply fragment layout before final bases/fixups are assigned.
  /// </summary>
  public void UsePostLinkProfile(PostLinkProfile profile) => this.UsePostLinkProfile(profile, 1);

  /// <summary>Also enables jump-only target alignment at the supplied target fetch granularity.</summary>
  public void UsePostLinkProfile(PostLinkProfile profile, int branchTargetAlignment) {
    ArgumentNullException.ThrowIfNull(profile);
    if (branchTargetAlignment is not (1 or 16))
      throw new ArgumentOutOfRangeException(nameof(branchTargetAlignment));
    this._postLinkProfile = profile;
    this._branchTargetAlignment = branchTargetAlignment;
  }

  /// <summary>Enables O0361 with optional O0268 direct-call counters; otherwise use static estimates.</summary>
  public void UseFunctionClustering(Ir.Profiling.IrProfile? profile = null) {
    this._clusterFunctions = true;
    this._callProfile = profile;
  }

  /// <summary>Enables O0377 for the supplied target when a post-link profile is also present.</summary>
  public void UseInstructionCachePlacement(TargetCost target)
    => this._instructionCacheTarget = target ?? throw new ArgumentNullException(nameof(target));

  /// <summary>Enables weighted working-set layout, taking precedence over a single post-link profile.</summary>
  public void UseScenarioLayout(ScenarioLayoutProfile profile, uint pageSize = 4096) {
    ArgumentNullException.ThrowIfNull(profile);
    if (pageSize == 0)
      throw new ArgumentOutOfRangeException(nameof(pageSize));
    this._scenarioLayoutProfile = profile;
    this._scenarioPageSize = pageSize;
  }

  /// <summary>
  /// Links <paramref name="main"/> (a unit-shaped image whose exports are the
  /// program's own procedures) into one image. Layout: main code, then each
  /// pulled unit's code; data areas concatenated after all code in the same order.
  /// </summary>
  public LinkedImage Link(PbuFile main) {
    var participating = this.ResolveUnits(main, out var symbols);

    // O0276 runs only after library extraction has fixed the program's actual unit set. Rewriting
    // changes code offsets but never symbol names/signatures/imports, so selection above remains valid;
    // rebuild the export indices afterwards because their PbuFile/PbuExport objects have changed.
    var weightedFallThrough = new List<PostLinkFallThroughStatistics>();
    // Only O0389 consumes measured cross-procedure call edges; the O0276 family sees local CFG edges.
    // O0404 first drops observations whose procedure no longer matches the profiled build.
    var profileStructure = PostLinkProfileMatcher.CaptureStructure(participating);
    this.ProfileMatchReport = null;
    var matchedProfile = this._postLinkProfile;
    if (matchedProfile is { Structure: not null }) {
      matchedProfile = PostLinkProfileMatcher.Match(matchedProfile, participating, profileStructure, out var report);
      this.ProfileMatchReport = report;
    }
    var localProfile = matchedProfile?.WithLocalEdgesOnly();
    var profileSuccessors = new Dictionary<(PbuFile Unit, PostLinkBlockId Block), IReadOnlyList<int>>();
    ScenarioLayoutReport? scenarioReport = null;
    if (this._scenarioLayoutProfile is { } scenarios) {
      // O0403 takes precedence over the single-profile O0276 family and O0361 clustering.
      scenarioReport = ScenarioLayout.Optimize(participating, scenarios, this._scenarioPageSize);
      symbols = new SymbolIndex();
      foreach (var unit in participating)
        symbols.Index(unit);
    } else if (this._clusterFunctions || this._postLinkProfile is not null) {
      List<PbuFile> LayOut(IReadOnlyList<PbuFile> units, bool allowSplit) {
        weightedFallThrough.Clear();
        var laidOut = new List<PbuFile>(units.Count);
        foreach (var unit in units) {
          var placed = this._clusterFunctions ? PostLinkLayoutRewriter.ClusterFunctions(unit, this._callProfile) : unit;
          if (localProfile is { } profile) {
            var layouts = PostLinkLayoutPlanner.Plan(placed, profile, out var statistics);
            weightedFallThrough.AddRange(statistics);
            placed = PostLinkLayoutRewriter.RewriteProfiled(placed, profile, layouts, allowSplit);
            placed = PostLinkLayoutRewriter.RewriteFunctions(placed, profile);
            // O0389 chains measured intra-unit direct calls into cross-procedure hot traces.
            placed = CrossFunctionHotTraceLayout.Rewrite(placed, matchedProfile!, planLocal: false);
            // O0386 then interleaves hot caller/callee paths inside contiguous procedure runs.
            placed = PostLinkLayoutRewriter.RewriteCallPaths(placed, profile);
            // O0387 places observed return continuations after their callee exits.
            placed = ReturnContinuationClustering.Run(placed, profile);
          }
          laidOut.Add(placed);
        }
        return laidOut;
      }

      var rewritten = LayOut(participating, true);
      // The single-segment image budget includes alignment and every participating unit's data.
      // A speculative split must not turn a previously linkable program into an oversized image.
      if (rewritten.Sum(unit => ((unit.Code.Length + 1L) & ~1L) + ((unit.Data.Length + 1L) & ~1L)) > 0x10000)
        rewritten = LayOut(participating, false);
      // O0375 keeps the planned layout unless the original or a packed one touches fewer pages.
      if (localProfile is { } workingSetProfile)
        rewritten = PostLinkWorkingSet.Minimize(participating, workingSetProfile, rewritten);
      if (localProfile is { } interproceduralProfile) {
        var interprocedural = rewritten
          .Select(unit => PostLinkLayoutRewriter.RewriteInterprocedural(unit, interproceduralProfile)).ToList();
        // A new jump can grow a unit even when its hot working set shrinks. Keep
        // the previous layout if the complete single-segment image would not fit.
        if (FitsSingleSegment(interprocedural))
          rewritten = interprocedural;
      }
      if (localProfile is { } steadyProfile)
        rewritten = SteadyStateCodeClustering.Rewrite(rewritten, steadyProfile);
      if (this.PostLinkPageModel is { } pageModel && localProfile is { } pageProfile)
        HotPagePacking.Run(rewritten, pageProfile, pageModel);
      var beforeAddressing = rewritten.ToArray();
      if (localProfile is { } outlineProfile) {
        // The ordinary layout fixes the total image budget. O0400 may spend spare code bytes
        // but must not turn a valid code+data image into one exceeding the single-segment model.
        var headroom = 65536L - rewritten.Sum(unit => AlignedLength(unit.Code.Length))
          - rewritten.Take(rewritten.Count - 1).Sum(unit => AlignedLength(unit.Data.Length))
          - rewritten[^1].Data.Length;
        var nextCodeBase = 0u;
        if (headroom >= 0)
          for (var index = 0; index < rewritten.Count; ++index) {
            var unit = rewritten[index];
            var oldLength = AlignedLength(unit.Code.Length);
            var maxLength = (oldLength + headroom) & ~1L;
            var placed = PageBoundaryOutlining.Run(unit, outlineProfile, nextCodeBase, maxLength);
            var newLength = AlignedLength(placed.Code.Length);
            headroom -= newLength - oldLength;
            nextCodeBase += (uint)newLength;
            rewritten[index] = placed;
          }
      }
      // O0377 pads hot entries last, once every clustering decision is final.
      if (this._instructionCacheTarget is { } target && localProfile is { } cacheProfile)
        rewritten = InstructionCachePlacement.Apply(rewritten, cacheProfile, target);
      // O0398 only inserts NOPs at hot jump targets of the final fragment layout, so no later
      // fragment rebuild can drop them; O0399 below treats a padded unit as address-sensitive.
      if (this._branchTargetAlignment > 1 && localProfile is { } alignmentProfile)
        rewritten = this.AlignBranchTargets(rewritten, alignmentProfile);
      // O0399 runs after every fragment rebuild: a later O0276-family rewrite would retarget a
      // merged block's jump at its survivor's start. Shrinking a unit moves every later unit, so
      // units at or before one whose final addresses O0400/O0377 chose are left alone.
      if (localProfile is { } mergeProfile) {
        var addressSensitive = -1;
        for (var index = 0; index < rewritten.Count; ++index)
          if (!ReferenceEquals(rewritten[index], beforeAddressing[index]))
            addressSensitive = index;
        var merged = new List<PbuFile>(rewritten.Count);
        for (var index = 0; index < rewritten.Count; ++index) {
          var placed = rewritten[index];
          var unit = index > addressSensitive ? ProfileWeightedTailMerging.Run(placed, mergeProfile) : placed;
          if (!ReferenceEquals(placed, unit)) {
            var original = placed.Fragments.ToDictionary(fragment => new PostLinkBlockId(fragment.Function, fragment.BlockId));
            foreach (var fragment in unit.Fragments) {
              var id = new PostLinkBlockId(fragment.Function, fragment.BlockId);
              var successors = original[id].Successors;
              if (!successors.SequenceEqual(fragment.Successors))
                profileSuccessors.Add((unit, id), successors);
            }
          }
          merged.Add(unit);
        }
        rewritten = merged;
      }
      participating = rewritten;
      symbols = new SymbolIndex();
      foreach (var unit in participating)
        symbols.Index(unit);
    }

    // O0396 may move whole code regions after resolution, leaving the data order untouched.
    var codeOrder = this._postLinkProfile is { } callProfile
      ? ImportCallLayout.Plan(participating, callProfile, symbols.Resolve)
      : participating;

    // 3. layout: code blocks back to back, then data blocks; BSS accumulates.
    // Blocks are kept word-aligned so the units' internal Align(2) data holds.
    var codeBase = new Dictionary<PbuFile, uint>(ReferenceEqualityComparer.Instance);
    var dataBase = new Dictionary<PbuFile, uint>(ReferenceEqualityComparer.Instance);
    var codeSize = 0u;
    var padding = new List<(uint Offset, uint Length)>();
    foreach (var unit in codeOrder) {
      if ((codeSize & 1u) != 0)
        padding.Add((codeSize, 1));
      codeSize = (codeSize + 1) & ~1u;
      codeBase[unit] = codeSize;
      codeSize += (uint)unit.Code.Length;
      EnsureNearSegmentSize(codeSize);
    }
    codeSize = (codeSize + 1) & ~1u; // the data area starts word-aligned behind the code
    EnsureNearSegmentSize(codeSize);
    var dataSize = 0u;
    var bssSize = 0u;
    foreach (var unit in participating) {
      dataSize = (dataSize + 1) & ~1u;
      dataBase[unit] = dataSize;
      dataSize += (uint)unit.Data.Length;
      EnsureNearSegmentSize(codeSize + dataSize);
      bssSize += unit.BssSize;
    }

    var code = new byte[codeSize];
    var data = new byte[dataSize];
    foreach (var unit in participating) {
      unit.Code.CopyTo(code, codeBase[unit]);
      unit.Data.CopyTo(data, dataBase[unit]);
    }

    // 4. apply fixups. A site sits in the code image, or - for a foreign far/data
    //    initializer (PbuFixup.InData) - in the data image. Data offsets are relative to
    //    the data base which the caller appends right after code, so a data target (and an
    //    MZ relocation in the data image) gets the code length added.
    var segmentSites = new List<int>();
    foreach (var unit in participating)
      foreach (var fixup in unit.Fixups) {
        var inData = fixup.InData;
        var blob = inData ? data : code;
        var site = (int)((inData ? dataBase[unit] : codeBase[unit]) + fixup.Offset);
        // where this site lands in the concatenated [code .. data] image the MZ writer emits
        var imageOffset = inData ? (int)(codeSize + dataBase[unit] + fixup.Offset) : site;
        switch (fixup.Kind) {
          case PbuFixupKind.NearCode:
            Patch16(blob, site, (ushort)(Read16(blob, site) + codeBase[unit]));
            break;

          case PbuFixupKind.DataOffset:
            Patch16(blob, site, (ushort)(Read16(blob, site) + codeSize + dataBase[unit]));
            break;

          case PbuFixupKind.Segment:
            segmentSites.Add(imageOffset);
            break;

          case PbuFixupKind.ImportCall or PbuFixupKind.ImportOffset: {
            if (fixup.Target >= unit.Imports.Count)
              throw new LinkException($"fixup in {unit.Name} references import #{fixup.Target} of {unit.Imports.Count}");
            var import = unit.Imports[fixup.Target];
            var (providerUnit, export) = symbols.Resolve(import.Name)!.Value;
            var target = codeBase[providerUnit] + export.CodeOffset;
            if (fixup.Kind == PbuFixupKind.ImportOffset)
              Patch16(blob, site, (ushort)(Read16(blob, site) + target)); // site keeps its addend
            else
              // E8 rel16 reaches every offset in this segment: IP wraps modulo 65536.
              // External relative jumps use the same fixup arithmetic.
              Patch16(blob, site, unchecked((ushort)(target - (uint)(imageOffset + 2))));
            break;
          }

          default:
            throw new LinkException($"unknown fixup kind {fixup.Kind} in {unit.Name}");
        }
      }

    // ResolvedExports holds every export at its final offset, keyed case-sensitively so
    // foreign case-only variants (_foo/_FOO) stay distinct. BASIC names are matched
    // case-insensitively during resolution (above); lookups here use the exact name.
    var resolved = symbols.BySensitive.ToDictionary(kv => kv.Key, kv => codeBase[kv.Value.Unit] + kv.Value.Export.CodeOffset, StringComparer.Ordinal);
    var fragments = participating
      .SelectMany(unit => LinkedLayoutMap.DescribeFragments(unit, codeBase[unit]).Select(fragment => fragment with {
        ProfileSuccessors = profileSuccessors.GetValueOrDefault((unit, new(fragment.Function, fragment.BlockId))),
      }))
      .OrderBy(fragment => fragment.Offset)
      .ToArray();
    return new(code, data, bssSize, segmentSites, resolved) {
      Fragments = fragments,
      WeightedFallThrough = weightedFallThrough.AsReadOnly(),
      ScenarioLayout = scenarioReport,
      ProfileStructure = profileStructure,
      RelativeFixups = participating.SelectMany(unit => LinkedLayoutMap.DescribeFixups(unit, codeBase[unit]))
        .OrderBy(fixup => fixup.InstructionOffset).ToArray(),
      KnownPadding = padding,
    };
  }

  private static void EnsureNearSegmentSize(uint size) {
    if (size > 0x10000)
      throw new LinkException($"linked image is {size} bytes - the single-segment model allows at most 64 KiB");
  }

  private List<PbuFile> AlignBranchTargets(List<PbuFile> units, PostLinkProfile profile) {
    var aligned = new List<PbuFile>(units.Count);
    var codeSize = 0u;
    var dataSize = 0u;
    foreach (var unit in units) {
      codeSize = (codeSize + 1) & ~1u;
      var candidate = PostLinkLayoutRewriter.AlignBranchTargets(unit, profile, codeSize, this._branchTargetAlignment);
      aligned.Add(candidate);
      codeSize += (uint)candidate.Code.Length;
      dataSize = ((dataSize + 1) & ~1u) + (uint)candidate.Data.Length;
    }

    // Alignment is optional; do not turn an otherwise valid near image into an oversized one.
    return ((codeSize + 1) & ~1u) + (ulong)dataSize > 0x10000 ? units : aligned;
  }

  private sealed class SymbolIndex {
    public Dictionary<string, (PbuFile Unit, PbuExport Export)> BySensitive { get; } = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (PbuFile Unit, PbuExport Export)> _byInsensitive = new(StringComparer.OrdinalIgnoreCase);

    public void Index(PbuFile unit) {
      foreach (var export in unit.Exports) {
        if (!this.BySensitive.TryAdd(export.Name, (unit, export)))
          throw new LinkException($"duplicate symbol {export.Name} (in {this.BySensitive[export.Name].Unit.Name} and {unit.Name})");
        if (!unit.Foreign && !this._byInsensitive.TryAdd(export.Name, (unit, export)))
          throw new LinkException($"duplicate symbol {export.Name} (in {this._byInsensitive[export.Name].Unit.Name} and {unit.Name})");
      }
    }

    public (PbuFile Unit, PbuExport Export)? Resolve(string name) {
      if (this.BySensitive.TryGetValue(name, out var s)) return s;
      if (this._byInsensitive.TryGetValue(name, out var i)) return i;
      if (!name.StartsWith('_') && this.BySensitive.TryGetValue("_" + name, out var u)) return u;
      return null;
    }
  }

  /// <summary>Resolves the participating unit set without assigning addresses or applying fixups.</summary>
  internal IReadOnlyList<PbuFile> ResolveUnits(PbuFile main) => this.ResolveUnits(main, out _);

  private List<PbuFile> ResolveUnits(PbuFile main, out SymbolIndex symbols) {
    // 1. decide which units participate: all mandatory ones, plus library units
    //    pulled in while imports remain unresolved (transitively)
    var participating = new List<PbuFile> { main };
    participating.AddRange(this._mandatoryUnits);

    symbols = new SymbolIndex();
    foreach (var unit in participating)
      symbols.Index(unit);

    for (var grew = true; grew;) {
      grew = false;
      foreach (var import in participating.SelectMany(u => u.Imports).ToList()) {
        if (symbols.Resolve(import.Name) != null)
          continue;
        var name = import.Name;
        var provider = this._libraries.Select(l => l.FindExporter(name) ?? (name.StartsWith('_') ? null : l.FindExporter("_" + name))).FirstOrDefault(u => u != null);
        // foreign OMF .LIBs resolve lazily: convert only the member that defines the symbol
        if (provider == null)
          foreach (var omf in this._omfLibraries)
            if (omf.Provide(name) is { } pulled) { provider = pulled; break; }
        // last resort: a C-startup-provided symbol a linked CRT routine references but never
        // executes on this (integer) path - contribute the safe stub once (docs/LINKER.md).
        if (provider == null && !this._crtSupportPulled && this._omfLibraries.Count > 0 && Omf.CrtSupport.Provides(name)) {
          provider = Omf.CrtSupport.Build();
          this._crtSupportPulled = true;
        }
        if (provider == null)
          continue; // reported below once the pull set is final
        participating.Add(provider);
        symbols.Index(provider);
        grew = true;
      }
    }

    // 2. verify all imports resolve with matching signatures
    foreach (var unit in participating)
      foreach (var import in unit.Imports) {
        if (symbols.Resolve(import.Name) is not { } found) {
          // a mangled C++ external the user has not ALIASed yet: surface the demangled
          // signature so they can write the matching DECLARE ... CDECL ALIAS "<symbol>".
          var hint = Omf.Demangle.Parse(import.Name) is { IsMangled: true } d
            ? $" (C++ {d.Scheme} symbol for {d.Pretty})"
            : "";
          throw new LinkException($"unresolved symbol {import.Name}{hint} (imported by {unit.Name})");
        }
        // hash 0 on either side = unchecked (runtime symbols and asm-level references)
        if (found.Export.SignatureHash != import.SignatureHash && found.Export.SignatureHash != 0 && import.SignatureHash != 0)
          throw new LinkException($"signature mismatch for {import.Name}: {unit.Name} expects a different parameter list than {found.Unit.Name} provides");
      }

    return participating;
  }
  private static bool FitsSingleSegment(IReadOnlyList<PbuFile> units) {
    var codeSize = 0UL;
    var dataSize = 0UL;
    foreach (var unit in units) {
      codeSize = ((codeSize + 1) & ~1UL) + (uint)unit.Code.Length;
      dataSize = ((dataSize + 1) & ~1UL) + (uint)unit.Data.Length;
    }
    return ((codeSize + 1) & ~1UL) + dataSize <= 0x10000;
  }

  private static long AlignedLength(int length) => ((long)length + 1) & ~1L;

  private static ushort Read16(byte[] image, int site) => (ushort)(image[site] | (image[site + 1] << 8));

  private static void Patch16(byte[] image, int site, ushort value) {
    image[site] = (byte)value;
    image[site + 1] = (byte)(value >> 8);
  }
}
