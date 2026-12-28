using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Semantics;

namespace PowerBasic.Compiler.CodeGen;

/// <summary>
/// Code segments ($SEGMENT, #891), after PBC 3.50's own model. Each $SEGMENT starts a code segment of
/// at most 64 KiB; the main segment keeps the module body, the runtime, DGROUP's data and the stack.
/// Every procedure of such a program is a far one (<see cref="FarCalls"/>): one in a far segment is
/// assembled by that segment's own <see cref="Assembler"/>, reached through its far vector in
/// DGROUP, and reaches the near runtime through a bridge in the main segment. The image is the main
/// segment's full 64 KiB with the far segments behind it, each on a paragraph, and the heaps behind
/// those.
/// </summary>
public sealed partial class CodeGenerator {

  private readonly SortedDictionary<int, Assembler> _farAssemblers = [];
  private readonly Dictionary<string, Label> _farVectors = new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<Label, Label> _farBridges = new(ReferenceEqualityComparer.Instance);
  private Assembler? _mainAssembler;

  private bool _segmentsPlaced;

  /// <summary>
  /// The size probe of <c>pbc --list --segment-each</c> (#978): every procedure goes to a far code
  /// segment of its own, numbered in source order, so each is measured with the far calling
  /// convention <c>$SEGMENT</c> gives it. A procedure that handles errors goes back to the main
  /// segment once lowering has said which those are, as far error handling needs.
  /// </summary>
  public bool SegmentEach { get; init; }

  /// <summary>True when a procedure was written behind a $SEGMENT, which makes every procedure far.</summary>
  private bool HasCodeSegments
    => model.ProcedureList.Any(proc => proc.CodeSegment > 0 && !proc.IsExternal)
       || this.SegmentEach && model.ProcedureList.Any(IsDefined);

  /// <summary>What the refusals below call the way the program was split.</summary>
  private string SegmentSource => this.SegmentEach ? "--segment-each" : "$SEGMENT";

  private static bool IsDefined(ProcedureSymbol proc) => !proc.IsExternal && proc.Body is not null;

  /// <summary>Under <see cref="SegmentEach"/>, numbers the defined procedures 1, 2, ... in source order, once.</summary>
  private void PlaceEachProcedureInItsOwnSegment() {
    if (!this.SegmentEach || this._segmentsPlaced)
      return;
    this._segmentsPlaced = true;
    var segment = 0;
    foreach (var proc in model.ProcedureList.Where(IsDefined))
      proc.CodeSegment = ++segment;
  }

  /// <summary>Under <see cref="SegmentEach"/>, moves every procedure lowering marked as handling errors to the main segment.</summary>
  private void KeepErrorHandlersInTheMainSegment(IrModule module) {
    if (!this.SegmentEach)
      return;
    foreach (var function in module.Functions.Where(function => function.HasErrorHandler && function.CodeSegment > 0)) {
      function.CodeSegment = 0;
      foreach (var proc in model.ProcedureList.Where(proc => IsDefined(proc)
          && IrLowering.IrNameOf(proc).Equals(function.Name, StringComparison.OrdinalIgnoreCase)))
        proc.CodeSegment = 0;
    }
  }

  /// <summary>The main segment's assembler, also while a far segment's is swapped in.</summary>
  private Assembler MainAssembler => this._mainAssembler ?? this._asm;

  /// <summary>
  /// Why this program's code segments cannot be built yet, or null when they can. Each of these
  /// reaches code through a near address or links code this compilation does not lay out.
  /// </summary>
  private string? CodeSegmentRefusal(bool emitCom, bool sampleLink) {
    if (!this.HasCodeSegments)
      return null;
    if (this._allowExternalCalls || this._isUnit || sampleLink)
      return $"{this.SegmentSource}: a program with more than one code segment cannot link units, libraries or objects yet";
    if (emitCom)
      return $"{this.SegmentSource}: a COM file is one segment; a program with more than one code segment needs $COMPILE EXE";
    if (this._backendModule is not { } module)
      return null;
    var graph = IrCallGraph.Build(module);
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration)) {
      if (function.HasInlineAsm)
        return $"{this.SegmentSource}: {function.Name} holds inline assembly, which may call a procedure near";
      if (graph.HasIndirectCallsFrom(function))
        return $"{this.SegmentSource}: {function.Name} calls through a pointer, which holds a near address";
      if (function.CodeSegment > 0 && function.HasErrorHandler)
        return $"{this.SegmentSource}: {function.Name} handles errors in a far code segment, which is not supported yet";
    }
    return null;
  }

  /// <summary>The calling rules for a function emitted into <paramref name="segment"/>, or null in a one-segment program.</summary>
  private FarCalls? FarCallsFor(int segment, bool procedure)
    => this.HasCodeSegments
      ? new(segment, procedure, this.CodeSegmentOf, this.FarVectorOf, this.FarBridgeOf)
      : null;

  /// <summary>Every procedure is far; the runtime, what it calls, and anything unrouted answer null.</summary>
  private int? CodeSegmentOf(string name) {
    if (this._backendModule?.FindFunction(name) is { CalledByRuntime: true })
      return null;
    if (this.GeneratedCalleeLabel(name) is not null || this.IsBackendSemanticMerge(name))
      return 0;
    return model.ProcedureList.FirstOrDefault(proc => !proc.IsExternal
        && IrLowering.IrNameOf(proc).Equals(name, StringComparison.OrdinalIgnoreCase)
        && this.BackendProcs().ContainsKey(proc))?.CodeSegment;
  }

  /// <summary>The far vector of a procedure: offset and segment, a dword in DGROUP the image layout fills in.</summary>
  private Mem FarVectorOf(string name) {
    if (!this._farVectors.TryGetValue(name, out var vector))
      this._farVectors[name] = vector = this.MainAssembler.DefineLabel("fv_" + name);
    return Mem.Dword(vector);
  }

  /// <summary>The main segment bridge a far segment calls a near routine through: CALL routine, RETF.</summary>
  private Label FarBridgeOf(Label target) {
    if (!this._farBridges.TryGetValue(target, out var bridge))
      this._farBridges[target] = bridge = this.MainAssembler.DefineLabel("fb_" + target.Name);
    return bridge;
  }

  /// <summary>The assembler of far code segment <paramref name="segment"/>, set up as the main one is.</summary>
  private Assembler FarAssembler(int segment) {
    if (this._farAssemblers.TryGetValue(segment, out var far))
      return far;
    var main = this.MainAssembler;
    far = Assembler.ForFarSegment(main);
    far.CacheLineBoundary = main.CacheLineBoundary;
    far.EnableSchedule = main.EnableSchedule;
    far.EncodingCost = main.EncodingCost;
    far.ScheduleCost = main.ScheduleCost;
    far.EnablePeephole = main.EnablePeephole;
    far.EnableJumpThreading = main.EnableJumpThreading;
    far.EnableLoadForwarding = main.EnableLoadForwarding;
    far.EnableJumpRelaxation = main.EnableJumpRelaxation;
    far.Allow386Jcc = main.Allow386Jcc;
    far.EnableTailMerge = main.EnableTailMerge;
    far.EnableBranchTailMerge = main.EnableBranchTailMerge;
    far.PreferLeaveInstruction = main.PreferLeaveInstruction;
    far.Allow186ImmediateShifts = main.Allow186ImmediateShifts;
    this._farAssemblers[segment] = far;
    return far;
  }

  /// <summary>Runs <paramref name="emit"/> with <see cref="_asm"/> on the assembler of <paramref name="segment"/>.</summary>
  private void InCodeSegment(int segment, Action emit) {
    if (segment == 0) {
      emit();
      return;
    }
    this._mainAssembler = this._asm;
    this._asm = this.FarAssembler(segment);
    try {
      emit();
    } finally {
      this._asm = this._mainAssembler;
      this._mainAssembler = null;
    }
  }

  /// <summary>A far procedure's arguments lie a word further from BP: the far return address is two words.</summary>
  private int[] FarParameterOffsets(int[] offsets)
    => this.HasCodeSegments ? [.. offsets.Select(offset => offset >= 0 ? offset + 2 : offset)] : offsets;

  /// <summary>Every label the code of all segments references: what seeds the runtime trimmer.</summary>
  private IEnumerable<(int Position, Label Target)> CodeReferences()
    => this._asm.LabelReferences().Concat(this._farAssemblers.Values.SelectMany(far => far.LabelReferences()));

  /// <summary>The bridges the far segments call near routines through, in the main segment.</summary>
  private void EmitFarBridges() {
    var asm = this.MainAssembler;
    foreach (var (target, bridge) in this._farBridges) {
      asm.MarkLabel(bridge);
      asm.Call(target);
      asm.Retf();
    }
  }

  /// <summary>The far vectors in DGROUP: an offset and a relocated segment word each, filled in by the layout.</summary>
  private void EmitFarVectors() {
    var asm = this.MainAssembler;
    if (!this.HasCodeSegments)
      return;
    asm.MarkLabel(DosRuntime.HeapBaseCellLabel);
    asm.Dw(0x1000);
    foreach (var vector in this._farVectors.Values) {
      asm.MarkLabel(vector);
      asm.Dw(0);
      asm.DwSegment();
    }
  }

  /// <summary>
  /// Assembles every far segment, now that the main one has its final layout, or reports the first
  /// that exceeds 64 KiB with PBC 3.50's own Error 408 and answers null.
  /// </summary>
  private IReadOnlyList<(int Segment, Assembler Assembler, byte[] Code)>? AssembleFarSegments() {
    var segments = new List<(int, Assembler, byte[])>();
    foreach (var (segment, far) in this._farAssemblers) {
      var code = far.ToArray();
      if (code.Length > 0x10000) {
        var names = string.Join(", ", model.ProcedureList.Where(proc => IsDefined(proc) && proc.CodeSegment == segment)
          .Select(proc => proc.Name));
        this.Errors.Add(new(default, $"Error 408: Segment exceeds 64k - code segment {segment} ({names}) is {code.Length} bytes"));
        return null;
      }
      segments.Add((segment, far, code));
      this._listingSegmentLengths[segment] = code.Length;
    }
    return segments;
  }

  /// <summary>
  /// The image of a program with far segments: the main segment's full 64 KiB, then each far
  /// segment on a paragraph. Fills in the far vectors, collects every relocated segment word and
  /// moves the heaps behind the far segments.
  /// </summary>
  private (byte[] Image, IReadOnlyList<int> Relocations) LayOutFarSegments(byte[] main,
      IReadOnlyList<(int Segment, Assembler Assembler, byte[] Code)> segments) {
    var paragraphs = new Dictionary<int, int> { [0] = 0 };
    var linear = Emit.LinkedImage.MainSegmentBytes;
    foreach (var (segment, _, code) in segments) {
      paragraphs[segment] = linear / 16;
      linear += (code.Length + 15) & ~15;
    }
    var image = new byte[linear];
    main.CopyTo(image, 0);
    var relocations = new List<int>(this.MainAssembler.SegmentRelocations);
    foreach (var (segment, far, code) in segments) {
      var at = paragraphs[segment] * 16;
      code.CopyTo(image, at);
      relocations.AddRange(far.SegmentRelocations.Select(site => at + site));
    }

    foreach (var (name, vector) in this._farVectors) {
      var entry = this.CalleeLabel(name)!;
      var segment = this.CodeSegmentOf(name)!.Value;
      var paragraph = paragraphs[segment];
      image[vector.Position] = (byte)entry.Position;
      image[vector.Position + 1] = (byte)(entry.Position >> 8);
      image[vector.Position + 2] = (byte)paragraph;
      image[vector.Position + 3] = (byte)(paragraph >> 8);
    }

    var heapBase = this.MainAssembler.Lbl(DosRuntime.HeapBaseCellLabel).Position;
    var heapParagraph = 0x1000 + (linear - Emit.LinkedImage.MainSegmentBytes) / 16;
    image[heapBase] = (byte)heapParagraph;
    image[heapBase + 1] = (byte)(heapParagraph >> 8);
    return (image, relocations);
  }
}
