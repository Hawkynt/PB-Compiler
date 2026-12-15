using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  private const int _DOS_LOAD_ALIGNMENT = 16;
  private const int _MAX_OUTLINING_TRIALS = 8;

  // Profile IDs are function-local and survive changes to the physical block list. The late
  // extraction runs after the ordinary optimizer, so repeating it from the same bound source
  // presents the same candidates before any trial-specific mutations.
  private sealed record LayoutCandidate(string Function, int BlockId);

  private bool _layoutOutliningTrial;
  private bool _layoutOutliningActive;
  private HashSet<LayoutCandidate> _layoutRequested = [];
  private readonly List<LayoutCandidate> _layoutCandidates = [];
  private readonly Dictionary<LayoutCandidate, IrFunction> _layoutHelpers = [];
  private readonly Dictionary<string, (Label Start, Label End)> _layoutCallerLabels =
    new(StringComparer.OrdinalIgnoreCase);

  internal int LayoutOutliningTrialCountForTesting { get; private set; }

  private bool CanTrialLayoutOutlining => this._layoutOutliningTrial
    && this.Optimize && this.OptimizeSpeed && !this.OptimizeSize && !this._isUnit && !this._allowExternalCalls
    && this.Cost.InstructionCacheLineBytes != 0;

  /// <summary>
  /// Compiles a standalone DOS artifact, retaining only cold extractions that establish a final
  /// instruction-cache fit. The caller supplies a fresh, identically configured generator and
  /// freshly bound model for each trial; the returned generator owns the winning artifact's
  /// diagnostics, labels and listing. Targets without cache geometry keep the ordinary pipeline.
  /// </summary>
  public static (CodeGenerator Generator, byte[] Image) CompileLayoutAwareDos(
      CodeGenerator initial, Func<CodeGenerator> createTrial, bool emitCom = false) {
    ArgumentNullException.ThrowIfNull(initial);
    ArgumentNullException.ThrowIfNull(createTrial);

    initial._layoutOutliningTrial = true;
    var current = (Generator: initial, Image: Emit(initial));
    if (!initial._layoutOutliningActive)
      return current;

    // Static O0275 remains the fallback if the unoutlined baseline itself cannot be routed.
    if (!IsValid(current)) {
      var fallback = createTrial();
      return (fallback, Emit(fallback));
    }

    var boundary = initial.Cost.InstructionCacheLineBytes;
    var accepted = new HashSet<LayoutCandidate>();
    var attempted = new HashSet<LayoutCandidate>();
    var trials = 0;
    while (trials < _MAX_OUTLINING_TRIALS) {
      var candidate = current.Generator._layoutCandidates.FirstOrDefault(item =>
        !accepted.Contains(item) && !attempted.Contains(item)
        && current.Generator.GetLayoutSpan(item.Function) is { } span
        && span.CrossesEveryPhase(boundary, _DOS_LOAD_ALIGNMENT));
      if (candidate is null)
        break;

      attempted.Add(candidate);
      ++trials;
      var trial = createTrial();
      trial._layoutOutliningTrial = true;
      trial._layoutRequested = [.. accepted, candidate];
      var alternative = (Generator: trial, Image: Emit(trial));
      if (!IsValid(alternative) || !trial.IsAcceptableLayout(current.Generator, candidate, accepted, boundary))
        continue;

      current = alternative;
      accepted.Add(candidate);
      attempted.Clear(); // a different placement can make an earlier rejected candidate profitable
    }

    current.Generator.LayoutOutliningTrialCountForTesting = trials;
    return current;

    byte[] Emit(CodeGenerator generator) => emitCom ? generator.EmitCom() : generator.EmitExecutable();

    static bool IsValid((CodeGenerator Generator, byte[] Image) result)
      => result.Image.Length != 0 && result.Generator.Errors.Count == 0;
  }

  private bool IsAcceptableLayout(CodeGenerator previous, LayoutCandidate candidate,
      IEnumerable<LayoutCandidate> accepted, int boundary) {
    if (!this._layoutOutliningActive || this.Cost.InstructionCacheLineBytes != boundary
        || !this.IsEmittedLayoutHelper(candidate)
        || previous.GetLayoutSpan(candidate.Function) is not { } before
        || this.GetLayoutSpan(candidate.Function) is not { } after
        || !LayoutAwareOutlining.EnablesFit(new(before, after), boundary, _DOS_LOAD_ALIGNMENT))
      return false;

    // A later extraction can move an earlier caller across a line. Keep all earlier wins, not just
    // the most recently measured one. A trial whose helper was reinlined is not an extraction.
    return accepted.All(item => this.IsEmittedLayoutHelper(item)
      && this.GetLayoutSpan(item.Function) is { } span && span.FitsEveryPhase(_DOS_LOAD_ALIGNMENT));
  }

  private bool IsEmittedLayoutHelper(LayoutCandidate candidate)
    => this._layoutHelpers.TryGetValue(candidate, out var helper)
       && ReferenceEquals(helper.Module, this._backendModule)
       && this._backendEmittedNames.Contains(helper.Name);

  private void PrepareLayoutOutlining(IrModule module) {
    this._layoutCandidates.Clear();
    this._layoutHelpers.Clear();
    var sourceNames = model.ProcedureList.Select(IrLowering.IrNameOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
    sourceNames.Add("main");
    var selected = new Dictionary<LayoutCandidate, IrBasicBlock>();

    ColdCodeOutlining.Run(module, (function, region, _) => {
      if (!sourceNames.Contains(function.Name) || function.ReturnsClosure || region[0].ProfileId is not { } id)
        return false;

      var candidate = new LayoutCandidate(function.Name, id);
      this._layoutCandidates.Add(candidate);
      if (!this._layoutRequested.Contains(candidate))
        return false;

      selected.Add(candidate, region[0]);
      return true;
    });

    foreach (var (candidate, entry) in selected)
      if (entry.Instructions is [IrCall { Callee: IrFunction helper }, IrRet])
        this._layoutHelpers.Add(candidate, helper);
  }

  private Label? BeginLayoutCaller() {
    if (!this._layoutOutliningActive)
      return null;

    var label = this._asm.DefineLabel();
    this._asm.MarkLabel(label);
    return label;
  }

  private void EndLayoutCaller(string function, Label? start) {
    if (!this._layoutOutliningActive || start is null)
      return;

    var end = this._asm.DefineLabel();
    this._asm.MarkLabel(end);
    this._layoutCallerLabels[function] = (start, end);
  }

  private IrCodeSpan? GetLayoutSpan(string function) {
    if (!this._layoutCallerLabels.TryGetValue(function, out var labels)
        || !labels.Start.IsBound || !labels.End.IsBound
        || labels.Start.Position < 0 || labels.End.Position <= labels.Start.Position)
      return null;

    // Read after ToArray/ToRelocatable: the assembler has already slid both labels during
    // scheduling, peephole rewriting and jump relaxation. COM labels include the PSP origin.
    return new((ulong)labels.Start.Position, (ulong)(labels.End.Position - labels.Start.Position));
  }
}
