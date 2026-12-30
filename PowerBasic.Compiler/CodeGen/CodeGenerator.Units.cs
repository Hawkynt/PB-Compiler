using System.Text;
using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  // $COMPILE UNIT / $LINK state: external calls allowed (resolved by the
  // linker), unit mode (no runtime emission), MZ relocation sites after linking
  private bool _isUnit;
  private bool _allowExternalCalls;
  private IReadOnlyList<int> _linkedSegmentSites = [];
  /// <summary>Paragraphs of foreign far segments placed behind the 64 KiB main segment by the last link (0 = single segment).</summary>
  private int _linkedFarParagraphs;

  // listing (--list) bookkeeping: the code/data split captured at emission time
  // (the data area begins where the code ends). Pure reporting, never affects output.
  private int _listingCodeLength;
  private int _listingDataLength;
  private IReadOnlyList<LinkedFragment> _listingLinkedFragments = [];
  private IReadOnlyDictionary<string, uint>? _listingLinkedExports;
  private LinkedImage? _listingLinkedImage;
  private PbuFile? _listingUnit;
  private readonly Dictionary<ProcedureSymbol, Label> _procedureEnds = new(ReferenceEqualityComparer.Instance);
  private readonly SortedDictionary<int, int> _listingSegmentLengths = [];

  /// <summary>
  /// Marks the end of every procedure so <see cref="DescribeImage()"/> can give its size (<c>--list</c>,
  /// #978). The label marks no byte; a build without it is the same image.
  /// </summary>
  public bool MeasureProcedures { get; init; }

  /// <summary>
  /// Builds a program that needs unwind records (#984) without them, so a measurement can tell what the
  /// records cost (#1009). An error that leaves a procedure then skips what the procedure owns.
  /// </summary>
  internal bool OmitUnwindRecords { get; init; }

  /// <summary>Whether this program links unwind records (#984).</summary>
  private bool UnwindRecords(SemanticModel model) => !this._isUnit && !this.OmitUnwindRecords && Ir.IrLowering.NeedsUnwindRecords(model);

  /// <summary>One procedure entry in a <see cref="ListingInfo"/>.</summary>
  /// <summary>
  /// One procedure entry in a <see cref="ListingInfo"/>. <paramref name="CodeOffset"/> counts from the
  /// start of code segment <paramref name="Segment"/>; <paramref name="Size"/> is the bytes from the
  /// entry to the end of the last block, inline code tables included, or -1 where it was not measured.
  /// </summary>
  public readonly record struct ListingProcedure(string Name, bool IsFunction, string Signature, int CodeOffset, bool IsExternal,
    int Segment = 0, int Size = -1);

  /// <summary>One code segment of a <see cref="ListingInfo"/>: 0 is the main one.</summary>
  public readonly record struct ListingSegment(int Segment, int Length);

  /// <summary>
  /// One named offset (a bound runtime label or a module data slot) in a <see cref="ListingInfo"/>.
  ///
  /// <para>
  /// <paramref name="IsConstant"/> distinguishes the two things a bound label can be. Most are
  /// positions - somewhere in the image the name stands for. A few are pure VALUES bound the same
  /// way: <c>rt_bss_words</c> is a word count, not a place. Reading one of those as an offset puts
  /// a phantom landmark in the middle of whatever code happens to sit at that number, so anything
  /// treating this list as a map of the image must skip them.
  /// </para>
  /// </summary>
  public readonly record struct ListingSymbol(string Name, int Offset, int Size, bool IsConstant = false);

  /// <summary>
  /// A read-only, post-emission snapshot of the compiled image for the <c>--list</c>
  /// front-end path: procedure offsets/signatures, bound runtime labels, module data
  /// slots and the code/data/bss sizes. Has no effect on code generation.
  /// </summary>
  public readonly record struct ListingInfo(
    int CodeLength,
    int DataLength,
    int BssSize,
    PbuCpuFlags CpuFlags,
    IReadOnlyList<ListingProcedure> Procedures,
    IReadOnlyList<ListingSymbol> RuntimeLabels,
    IReadOnlyList<ListingSymbol> DataSlots) {
    public IReadOnlyList<LinkedFragment> Fragments { get; init; } = [];
    /// <summary>Every code segment with its length, the main one first; only the main one in a one-segment program.</summary>
    public IReadOnlyList<ListingSegment> CodeSegments { get; init; } = [];
    public LinkedImage? Layout { get; init; }
    public IReadOnlyDictionary<PostLinkBlockId, ulong>? BlockCounts { get; init; }
  }

  /// <summary>
  /// Builds a <see cref="ListingInfo"/> from the just-emitted image. Call AFTER
  /// <see cref="EmitExecutable(IReadOnlyList{PbuFile}, IReadOnlyList{PblFile}, IReadOnlyList{Emit.Omf.OmfLibrary})"/>
  /// or <see cref="EmitUnit"/> - the procedure/data labels are bound to their final
  /// offsets only then. Pure reporting (read-only), so it never alters output.
  /// </summary>
  public ListingInfo DescribeImage() => this.DescribeImage(includeLayout: false);

  /// <summary>Optionally includes the final block map for whole-image reporting.</summary>
  public ListingInfo DescribeImage(bool includeLayout) {
    var relocatable = includeLayout && this._listingLinkedImage == null && this._listingUnit == null
      ? this._asm.ToPostLinkRelocatable()
      : this._asm.ToRelocatable();
    var bound = relocatable.BoundLabels;

    var procedures = this._procLabels
      .Select(kv => new ListingProcedure(
        kv.Key.Name,
        kv.Key.IsFunction,
        SignatureOf(kv.Key),
        this._listingLinkedExports is { } exports && exports.TryGetValue(ExternalNameDecoration.LinkName(kv.Key), out var offset)
          ? checked((int)offset) : kv.Value.IsBound ? kv.Value.Position : -1,
        kv.Key.IsExternal,
        kv.Key.IsExternal ? 0 : kv.Key.CodeSegment,
        this._procedureEnds.TryGetValue(kv.Key, out var end) && end.IsBound && kv.Value.IsBound
          ? end.Position - kv.Value.Position : -1))
      .OrderBy(p => p.IsExternal)        // defined first, then link-resolved
      .ThenBy(p => p.Segment)
      .ThenBy(p => p.CodeOffset)
      .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
      .ToList();

    // bound rt_* labels are the program's runtime surface (DescribeImage is the only consumer)
    var runtimeLabels = bound
      .Where(kv => kv.Key.StartsWith("rt_", StringComparison.Ordinal))
      .OrderBy(kv => kv.Value)
      .ThenBy(kv => kv.Key, StringComparer.Ordinal)
      .Select(kv => new ListingSymbol(kv.Key, kv.Value, 0, this._asm.Lbl(kv.Key).IsConstant))
      .ToList();

    var dataSlots = this._variableSlots
      .Where(kv => kv.Value.IsBound)
      .Select(kv => new ListingSymbol(kv.Key.Name, kv.Value.Position, Math.Max(kv.Key.Type.Size, 1)))
      .OrderBy(s => s.Offset)
      .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
      .ToList();

    // BSS spans rt_bss_off..rt_bss_end when virtual BSS is enabled (pb36 self-contained main)
    var bssSize = bound.TryGetValue("rt_bss_off", out var bssOff) && bound.TryGetValue("rt_bss_end", out var bssEnd)
      ? Math.Max(bssEnd - bssOff, 0)
      : 0;

    var codeLength = this._listingCodeLength > 0 ? this._listingCodeLength : relocatable.Image.Length;
    var info = new ListingInfo(codeLength, this._listingDataLength, bssSize, this.CpuRequirementFlags(),
      procedures, runtimeLabels, dataSlots) {
      Fragments = this._listingLinkedFragments,
      CodeSegments = [new(0, codeLength), .. this._listingSegmentLengths.Select(pair => new ListingSegment(pair.Key, pair.Value))],
    };
    if (!includeLayout)
      return info;
    var layout = this._listingLinkedImage ?? this.DescribeUnlinkedLayout(relocatable, codeLength);
    return info with {
      Layout = layout,
      BlockCounts = this.PostLinkProfile?.BlockCounts.ToDictionary(pair => pair.Key, pair => pair.Value),
    };
  }

  private LinkedImage DescribeUnlinkedLayout(RelocatableImage image, int codeLength) {
    var unit = this._listingUnit;
    if (unit == null) {
      unit = new PbuFile { Name = "MAIN", Code = image.Image };
      this.PopulatePostLinkMetadata(unit, image, Math.Min(codeLength, image.Image.Length));
    }
    return new(unit.Code, unit.Data, unit.BssSize, [], new Dictionary<string, uint>()) {
      Fragments = LinkedLayoutMap.DescribeFragments(unit, 0).OrderBy(fragment => fragment.Offset).ToArray(),
      RelativeFixups = unit.RelativeFixups.OrderBy(fixup => fixup.InstructionOffset).ToArray(),
    };
  }

  /// <summary>The unit-style CPU/feature requirement flags derived from $CPU (listing/header reporting).</summary>
  private PbuCpuFlags CpuRequirementFlags() {
    var flags = PbuCpuFlags.None;
    if (this.Has32BitCpu)
      flags |= PbuCpuFlags.Needs386;
    if (this.Cpu486)
      flags |= PbuCpuFlags.Needs386; // 486 still requires (at least) a 386
    return flags;
  }

  /// <summary>
  /// Compiles a <c>$COMPILE UNIT</c> module: only procedures (module-level
  /// executable code is an error), every defined SUB/FUNCTION exported, every
  /// DECLAREd-but-undefined procedure and referenced runtime symbol imported.
  /// </summary>
  public PbuFile EmitUnit(string name) {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    var asm = this._asm;
    this._isUnit = true;
    this._allowExternalCalls = true;
    this.ValidateRegisterConventions();
    this.ResetPostLinkFunctions();
    this._scratch = asm.DefineLabel("cg_scratch");
    if (model.ProcedureList.Any(p => p.Body != null && AstWalker.DescendantNodes(p.Body).OfType<ArenaStmt>().Any())) {
      this.Errors.Add(new(default, "an ARENA block is not supported in separately compiled DOS units"));
      return new PbuFile { Name = name, CpuFlags = this.CpuRequirementFlags() };
    }
    this._rt.BindExternal(asm);

    // Unit compilation uses the exact same Bound AST -> HIR -> SSA -> Low IR -> x86-16 route as
    // executables. No syntax-level optimizer is allowed to mutate the bound model before lowering:
    // separate compilation constrains interprocedural legality through module.OwnsProcedureAbi,
    // while intra-procedure optimization belongs to IrMiddleEndPipeline.
    foreach (var statement in model.MainBody)
      switch (statement) {
        case MetaStmt or EquateStmt or DefTypeStmt or LabelStmt:
          break; // bookkeeping - nothing to execute

        case DataStmt d:
          this.Errors.Add(new(d.Position, "DATA is only allowed in the main module, not in a $COMPILE UNIT"));
          break;

        case DimStmt: // static module storage is laid out at compile time; dynamic
          break;      // descriptors start zeroed - procedures DIM/REDIM them at run time

        default:
          this.Errors.Add(new(statement.Position, "module-level code is not allowed in a $COMPILE UNIT"));
          break;
      }

    // A compiled unit is now an IR/x86-16 product, not a hybrid container. Build the machine map
    // once and require every source definition to be present before emitting a byte; an unsupported
    // construct is a compile error rather than permission to re-enter the retired syntax emitter.
    var backend = this.BackendProcs();
    foreach (var proc in model.Procedures.Values)
      if (!proc.IsExternal && !backend.ContainsKey(proc))
        this.Errors.Add(new(proc.Position,
          $"IR/x86-16 unit compilation has no machine body for '{proc.Name}': "
          + (this._backendDeclines.LastOrDefault(d => d.Name.Equals(proc.Name, StringComparison.OrdinalIgnoreCase)).Reason
             ?? "unknown backend decline")));
    if (this.Errors.Count > 0)
      return new PbuFile { Name = name, CpuFlags = this.CpuRequirementFlags() };

    foreach (var proc in model.Procedures.Values)
      if (!proc.IsExternal)
        this.EmitBackendFunction(proc);

    this.EmitFarThunks();
    asm.Align(2, 0x90); // word-align so the data area stays aligned wherever the code lands
    var codeLength = asm.Position;
    this._listingCodeLength = codeLength; // listing: code/data split for DescribeImage
    this.EmitDataArea();
    asm.Align(2);
    this._listingDataLength = asm.Position - codeLength;

    var relocatable = asm.ToPostLinkRelocatable();
    var unit = new PbuFile { Name = name, CpuFlags = this.CpuRequirementFlags() };
    foreach (var (proc, label) in this._procLabels)
      if (!proc.IsExternal)
        unit.Exports.Add(new(ExternalNameDecoration.LinkName(proc), proc.IsFunction ? PbuExportKind.Function : PbuExportKind.Sub,
          PbuFile.HashSignature(SignatureOf(proc)), (uint)label.Position));

    this.AddImportsAndFixups(unit, relocatable, codeLength);
    this.PopulatePostLinkMetadata(unit, relocatable, codeLength);
    unit.Code = relocatable.Image[..codeLength];
    unit.Data = relocatable.Image[codeLength..];
    unit.LinkTimeIr = this._unitLinkTimeIr;
    this._listingUnit = unit;
    return unit;
  }

  /// <summary>
  /// Links the already-emitted main image against <paramref name="units"/> and
  /// <paramref name="libraries"/>: the main program becomes a unit-shaped image
  /// whose code blob keeps its own data inside (all internal references are
  /// final because the main image always lands at offset 0), exporting its
  /// defined procedures plus every bound runtime symbol so unit imports
  /// (rt_*) resolve against the embedded runtime.
  /// </summary>
  private byte[] LinkImage(IReadOnlyList<PbuFile> units, IReadOnlyList<PblFile> libraries, IReadOnlyList<Emit.Omf.OmfLibrary> omfLibraries) {
    var relocatable = this._asm.ToPostLinkRelocatable();
    var main = new PbuFile { Name = "MAIN", Code = relocatable.Image, CpuFlags = this.CpuRequirementFlags() };

    foreach (var (proc, label) in this._procLabels)
      if (!proc.IsExternal)
        main.Exports.Add(new(ExternalNameDecoration.LinkName(proc), proc.IsFunction ? PbuExportKind.Function : PbuExportKind.Sub,
          PbuFile.HashSignature(SignatureOf(proc)), (uint)label.Position));

    // runtime export table: every bound named label (rt_*), hash 0 = unchecked
    foreach (var (symbol, position) in relocatable.BoundLabels)
      main.Exports.Add(new(symbol, PbuExportKind.Sub, 0u, (uint)position));

    this.AddImportsAndFixups(main, relocatable, relocatable.Image.Length);
    this.PopulatePostLinkMetadata(main, relocatable,
      this._listingCodeLength > 0 ? this._listingCodeLength : relocatable.Image.Length);

    Linker CreateLinker(PostLinkProfile? profile) {
      var linker = new Linker { PostLinkPageModel = this.PostLinkPageModel };
      if (this.Optimize)
        linker.UseFunctionClustering(this.FunctionClusteringProfile ?? this._backendModule?.Profile);
      if (this.LayoutScenarios is { } scenarios)
        linker.UseScenarioLayout(scenarios, this.ScenarioPageSize);
      else if (profile is not null) {
        linker.UsePostLinkProfile(profile, this.Optimize ? this.Cost.BranchTargetAlignment : 1);
        if (this.Optimize)
          linker.UseInstructionCachePlacement(this.Cost);
      }
      foreach (var unit in units)
        linker.AddUnit(unit);
      foreach (var library in libraries)
        linker.AddLibrary(library);
      foreach (var omf in omfLibraries)
        linker.AddOmfLibrary(omf);
      return linker;
    }
    this.PostLinkProfileMatchReport = null;
    this._linkedFarParagraphs = 0;

    try {
      var linker = CreateLinker(this.PostLinkProfile);
      var linked = linker.Link(main);
      this.PostLinkProfileMatchReport = linker.ProfileMatchReport;
      if (this.CapturePostLinkSamples)
        this.PostLinkSampleFingerprint = DosSampleCapture.Fingerprint(linked);
      if (this.PostLinkSamples is { } capture) {
        var sampled = capture.Attribute(linked);
        if (sampled.BlockCounts.Count != 0) {
          var sampledLinker = CreateLinker(sampled);
          linked = sampledLinker.Link(main);
          this.PostLinkProfileMatchReport = sampledLinker.ProfileMatchReport;
        }
      }
      if (linked.Code.Length + linked.Data.Length > 0x10000) {
        this.Errors.Add(new(default, $"linked image is {linked.Code.Length + linked.Data.Length} bytes - the single-segment model allows at most 64 KiB"));
        return [];
      }
      this.LastScenarioLayout = linked.ScenarioLayout;
      this._linkedSegmentSites = linked.SegmentRelocationSites;
      this._listingLinkedFragments = linked.Fragments;
      this._listingLinkedExports = linked.ResolvedExports;
      this._listingLinkedImage = linked;
      this._linkedFarParagraphs = linked.FarParagraphs;
      if (linked.Far.Length == 0)
        return [.. linked.Code, .. linked.Data];
      PlaceHeapsBehindFarSegments(linked);
      return linked.ToLoadImage();
    } catch (Exception e) when (e is LinkException or InvalidDataException) {
      this.Errors.Add(new(default, $"link: {e.Message}"));
      return [];
    } catch (Emit.Omf.OmfException e) {
      // a lazily-pulled foreign library member uses an OMF feature the tiny model cannot host
      this.Errors.Add(new(default, $"link: {e.Message}"));
      return [];
    }
  }

  /// <summary>
  /// A multi-segment link puts foreign far segments at paragraph 1000h behind the main segment -
  /// exactly where the startup places the string and array heaps. Raise the startup's
  /// <c>ADD AX,1000h</c> by the far area's paragraphs so the heaps follow it instead.
  /// </summary>
  private static void PlaceHeapsBehindFarSegments(LinkedImage linked) {
    if (!linked.ResolvedExports.TryGetValue(Runtime.DosRuntime.HeapBaseLabel, out var at))
      throw new LinkException("the runtime startup has no heap base to move behind the far segments");
    var site = (int)at + linked.Code[(int)at] switch {
      0x05 => 1,                                                   // ADD AX,imm16
      0x81 when linked.Code[(int)at + 1] == 0xC0 => 2,             // ADD AX,imm16 (ModR/M form)
      _ => throw new LinkException($"unexpected heap base instruction {linked.Code[(int)at]:X2}"),
    };
    var value = linked.Code[site] | linked.Code[site + 1] << 8;
    if (value != 0x1000)
      throw new LinkException($"unexpected heap base {value:X4}");
    value += linked.FarParagraphs;
    linked.Code[site] = (byte)value;
    linked.Code[site + 1] = (byte)(value >> 8);
  }

  /// <summary>
  /// Converts assembler relocations into PBU imports + fixups: internal
  /// absolute references become NearCode/DataOffset (split at
  /// <paramref name="codeLength"/>), segment words become Segment fixups, and
  /// external references become ImportCall (near displacement) or ImportOffset
  /// (absolute, addend kept in the site). Import hashes come from the DECLAREd
  /// signature; non-procedure symbols (runtime imports) hash as 0.
  /// </summary>
  private void AddImportsAndFixups(PbuFile unit, RelocatableImage relocatable, int codeLength) {
    var image = relocatable.Image;
    var importIndex = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);

    ushort ImportOf(string symbol) {
      if (importIndex.TryGetValue(symbol, out var index))
        return index;

      importIndex[symbol] = index = (ushort)unit.Imports.Count;
      var hash = model.Procedures.TryGetValue(symbol, out var proc) ? PbuFile.HashSignature(SignatureOf(proc)) : 0u;
      unit.Imports.Add(new(symbol, hash));
      return index;
    }

    foreach (var (site, kind, symbol) in relocatable.Relocations) {
      if (site >= codeLength) {
        this.Errors.Add(new(default, $"unit data area may not contain relocations (offset {site:X4})"));
        continue;
      }

      switch (kind) {
        case AsmRelocationKind.Absolute: {
          var value = image[site] | image[site + 1] << 8;
          if (value < codeLength) {
            unit.Fixups.Add(new((uint)site, PbuFixupKind.NearCode, 0));
            break;
          }
          value -= codeLength; // store relative to the unit's data base
          image[site] = (byte)value;
          image[site + 1] = (byte)(value >> 8);
          unit.Fixups.Add(new((uint)site, PbuFixupKind.DataOffset, 0));
          break;
        }

        case AsmRelocationKind.Segment:
          unit.Fixups.Add(new((uint)site, PbuFixupKind.Segment, 0));
          break;

        case AsmRelocationKind.ExternalRelative:
          unit.Fixups.Add(new((uint)site, PbuFixupKind.ImportCall, ImportOf(symbol!)));
          break;

        default:
          unit.Fixups.Add(new((uint)site, PbuFixupKind.ImportOffset, ImportOf(symbol!)));
          break;
      }
    }
  }

  #region canonical signatures

  /// <summary>
  /// The canonical signature string hashed into PBU exports/imports:
  /// <c>NAME(byval:type,byref:type,seg:type,...)-&gt;returntype</c> using
  /// lower-case PB type names (array parameters append <c>()</c>); hashing is
  /// case-insensitive. Documented in docs/FORMATS.md.
  /// </summary>
  public static string SignatureOf(ProcedureSymbol proc) {
    ArgumentNullException.ThrowIfNull(proc);
    var text = new StringBuilder(proc.Name).Append('(');
    for (var i = 0; i < proc.Parameters.Count; ++i) {
      if (i > 0)
        text.Append(',');
      var parameter = proc.Parameters[i];
      text.Append(parameter.ByVal ? "byval" : parameter.Seg ? "seg" : "byref").Append(':').Append(TypeNameOf(parameter.Type));
    }
    text.Append(')');
    if (proc.IsFunction)
      text.Append("->").Append(TypeNameOf(proc.ReturnType ?? PbType.Integer));
    return text.ToString();
  }

  private static string TypeNameOf(PbType type) => type switch {
    ScalarType s => s.Kind.ToString().ToLowerInvariant(),
    StringType => "string",
    FixedStringType f => $"string*{f.Length}",
    FlexType => "flex",
    AnyType => "any",
    UdtType u => u.Name,
    ArrayType a => TypeNameOf(a.Element) + "()",
    _ => "?",
  };

  #endregion
}
