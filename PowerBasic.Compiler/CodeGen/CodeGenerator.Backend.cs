using System.Linq;
using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Backend.Targets;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {

  // eligible functions compiled by the x86-16 back end, with their selected+scheduled machine IR,
  // register allocation, and the middle-end proof that no fixed local frame storage survived.
  // null until first queried.
  private Dictionary<ProcedureSymbol, (IrMachineFunction Machine, bool ElideFrame)>? _backendProcs;

  // Execution evidence for the architecture tests: routing proves a function selected and allocated,
  // while this set proves its final bytes actually passed through X86ProductionEmitter. Keep the two
  // signals separate so an artifact-level shortcut cannot satisfy the production-path gate.
  private readonly HashSet<string> _backendEmittedNames = new(StringComparer.OrdinalIgnoreCase);
  internal IReadOnlyCollection<string> BackendEmittedNamesForTesting => this._backendEmittedNames;
  internal int CodeAlignmentPaddingForTesting => this._asm.CodeAlignmentPaddingBytes;
  internal int LoopAlignmentPaddingForTesting => this._asm.LoopAlignmentPaddingBytes;

  // the routed frame of a SOURCE procedure whose IR signature an interprocedural pass rewrote. It is
  // the same IR-derived layout a generated definition gets, kept here because the declaration the
  // ordinary path reads is no longer what the call sites push.
  private Dictionary<ProcedureSymbol, X86DefinitionStackLayout>? _backendRewrittenFrames;

  /// <summary>
  /// Set when a first routing pass would have emitted a rewritten source signature alongside a caller
  /// the direct path owns, so the second must forbid the rewrites outright. It only ever moves from
  /// false to true, which is what bounds the re-decision at one repeat.
  /// </summary>
  private bool _backendAbiRewriteDenied;
  private IReadOnlyDictionary<IrFunction, IrCmpPred>? _returnedConditions;
  internal int ReturnedConditionCountForTesting => this._returnedConditions?.Count ?? 0;

  // A direct-emitted or foreign body can observe the shared runtime heap without being visible
  // to the IR pass. Disable sinking on the second routing attempt if any body stayed outside IR.
  private bool _backendHeapSinkingDenied;

  /// <summary>
  /// What the x86-16 selector is compiling for: the instruction set the directives declared and the
  /// objective they asked for. It is assembled here rather than passed piecemeal because both answers
  /// have to match the direct emitter's exactly - the two paths emit into ONE image, so a routed
  /// function assuming a 386 while a directly-emitted one does not is a program with two targets in it.
  /// </summary>
  private Backend.SelectionTarget SelectionTarget => new(
    Optimize: this.Optimize,
    OptimizeSpeed: this.OptimizeSpeed, OptimizeSize: this.OptimizeSize,
    Cost: this.SelectionCost, CpuLevel: this._rt.Target.CpuLevel, HardwareX87: this._asm.X87Sink is null,
    ReturnedConditions: this._returnedConditions) {
    IndependentWordCells = this.Optimize && this.OptimizeSpeed ? this.IndependentWordCells() : null,
    HasSse = this._rt.Target.HasSse,
    CaseArmProfile = this.CaseArmProfile,
    WrappingQuadArithmetic = Syntax.DialectFacts.IsAvailable(Syntax.LanguageFeature.WrappingQuadArithmetic, this._rt.Dialect),
  };

  /// <summary>The module body compiled by the x86-16 back end, when the whole of it selects and allocates.</summary>
  private IrMachineFunction? _backendMain;

  // every procedure (and the module body) the routing considered and did not take, with the reason
  // the routing itself gave. Filled by BackendProcs/BackendMain as they decide; see BackendDeclines.
  private readonly List<(string Name, string Reason)> _backendDeclines = [];

  // The declines of every routing attempt that was decided again because its readers of shared data
  // ended up split. The re-decision starts from an empty _backendDeclines, so without this copy a
  // second attempt that fails too reports only the consequences of the split - "the shared dynamic
  // array ... is the direct emitter's" - and never the procedure whose decline caused it (#952).
  private readonly List<(string Name, string Reason)> _earlierRoutingDeclines = [];

  private bool _backendMainKnown;

  // the IR module the routed functions came from - a back-end reference to a string literal names the
  // IR's global (".str0"), and the bytes behind it are what map it onto this codegen's literal pool
  private IrModule? _backendModule;

  /// <summary>Optional execution counts attached to the lowered DOS module before optimization.</summary>
  public IrProfile? Profile { get; init; }

  /// <summary>Optional ASCII DOS pathname for a training executable's counter snapshot.</summary>
  public string? ProfileOutput { get; init; }
  private byte[]? _profileSnapshot;

  public static bool IsDosProfilePath(string path) => path is { Length: >= 1 and <= 127 }
    && path.All(character => character is >= ' ' and <= '~');

  internal IrModule? BackendModuleForTesting => this._backendModule;

  /// <summary>
  /// How a type reads in a decline message. The census ranks the remaining work by these names, so
  /// they are the SOURCE spellings rather than the class names of the type model.
  /// </summary>
  private static string DescribeType(PbType type) => type switch {
    ScalarType s => s.Kind.ToString().ToUpperInvariant(),
    StringType => "STRING",
    FixedStringType => "STRING * n",
    AsciizType => "ASCIIZ * n",
    FlexType => "FLEX",
    BcdType b => b.IsFixedPoint ? "FIX" : "BCD",
    WideIntType w => $"INT{w.ByteSize * 8}",
    PointerType => "pointer",
    ProcPtrType => "delegate",
    UdtType u => u.IsUnion ? "UNION" : "TYPE",
    ArrayType => "array",
    MbfType => "MBF float",
    AnyType => "ANY",
    _ => type.GetType().Name,
  };

  /// <summary>
  /// Why <paramref name="proc"/> may not be OFFERED to the x86-16 back end - the SHAPE test that runs
  /// before the lowering's verdict is consulted at all - or null when it is eligible.
  ///
  /// <para>
  /// This is a named function rather than the chain of <c>continue</c>s it used to be inside
  /// <see cref="BackendProcs"/>, because the coverage census has to be able to ASK it. A procedure
  /// this filter rejects reaches neither selection nor allocation, so it appears in neither of their
  /// histograms - and a census built on those alone counts it as neither a success nor a decline.
  /// That is how a coverage number reaches 262/262 while whole constructs (a QUAD parameter, a BYTE
  /// one, a string one) silently fall back to the direct emitter. After <c>CodeGen/</c> is retired
  /// there is no fallback, so every reason below is a compile failure in waiting; the census counts
  /// them as declines for exactly that reason.
  /// </para>
  /// </summary>
  public static string? BackendFilterReason(ProcedureSymbol proc) {
    if (proc.IsExternal || proc.Body is null)
      return "filter: external declaration - there is no body here to route";
    // Procedure-local ON ERROR / RESUME / TRY no longer changes eligibility. The lowering already
    // emits the handler intrinsics and selection expands them inline; ProcedureErrorHandlerPreservation
    // adds the one ABI rule the module body does not need - save the caller's handler triple on entry
    // and restore it before each return.
    return BackendAbiReason(proc);
  }

  /// <summary>
  /// Why a procedure definition cannot use the routed frame ABI, or null when it can. All near
  /// conventions are supported: BASIC/PASCAL push left-to-right, CDECL/STDCALL push right-to-left,
  /// CDECL is caller-clean, and FASTCALL/WATCALL take their leading arguments in registers which the
  /// routed prologue pushes into the negative frame cells LayoutFrame assigned them.
  ///
  /// <para>
  /// WATCALL models Watcom's LONG pairs and stacked floats as well as its word arguments; MSFASTCALL
  /// and BCFASTCALL carry the vendors' typed rules, and the repository's FASTCALL stays word-only.
  /// Sharing <see cref="HasUnsupportedRegisterParam"/> with the call side keeps
  /// a definition and its call sites from disagreeing about which shapes exist.
  /// </para>
  /// </summary>
  private static string? BackendAbiReason(ProcedureSymbol proc) {
    if (HasUnsupportedRegisterParam(proc))
      return $"filter: {proc.CallConv} register-convention argument shape is not modelled";
    return BackendAbiShapeReason(proc);
  }

  /// <summary>
  /// Why a call site cannot use a declared external ABI. Every near convention is selectable for
  /// its implemented value shapes; the register conventions share X86CallAbi.PlanRegisterArguments.
  /// </summary>
  private static string? BackendCallAbiReason(ProcedureSymbol proc) {
    if (HasUnsupportedRegisterParam(proc))
      return $"filter: {proc.CallConv} register-convention argument shape is not modelled";
    return BackendAbiShapeReason(proc);
  }

  private static string? BackendAbiShapeReason(ProcedureSymbol proc) {
    // a FUNCTION with no resolved return type is refused along with the rest, exactly as the pattern
    // this replaced did - `null is not ScalarType{...}` was true, and the shape has no ABI either way
    // A bound structure return is a void machine return; its trailing BYREF parameter carries the result.
    if (proc.IsFunction && (proc.ReturnType is not { } returnType
        || !IsBackendResultAbiType(returnType) && (proc.IsExternal || returnType is not MbfType)
          && !(proc.HasSretParam && !proc.IsExternal && proc.CallConv == CallConvention.Basic)
          && !Ir.IrLowering.IsWideResultProcedure(proc)))
      return $"filter: return type outside the routed ABI "
        + $"({(proc.ReturnType is null ? "unresolved" : DescribeType(proc.ReturnType))})";
    foreach (var parameter in proc.Parameters) {
      // Wide values use our internal pointer/copy-in convention, not a foreign stack ABI.
      if (parameter.Type is WideIntType && !proc.IsExternal
          && proc.CallConv is CallConvention.Basic or CallConvention.Pascal)
        continue;
      // Both record modes use a near pointer. BYREF adopts the caller's storage; BYVAL copies
      // it into a private frame slot on entry. Only definitions with our own BASIC/PASCAL ABI
      // can use the copy-in convention: a foreign aggregate's stack representation is unknown.
      if (!parameter.ByVal && parameter.Type is UdtType)
        continue;
      if (IsBackendRecordCopyParameter(proc, parameter))
        continue;
      // An array parameter is one near pointer to the caller's descriptor, exactly as it is for the
      // direct emitter. The descriptor's own layout crosses the boundary, not the element storage.
      if (!parameter.ByVal && parameter.Type is ArrayType)
        continue;
      // Every other near BYREF argument is one pointer word too, but its pointee must be a value shape
      // the routed lowering already models. Dynamic strings use the word as a handle-cell pointer.
      if (!parameter.ByVal && parameter.Type is not MbfType && !IsBackendAbiType(parameter.Type))
        return $"filter: BYREF parameter ({DescribeType(parameter.Type)})";
      if (parameter.ByVal && !IsBackendByValParameterAbiType(parameter.Type))
        return $"filter: parameter type outside the routed ABI ({DescribeType(parameter.Type)})";
    }
    return null;
  }

  /// <summary>
  /// The value shapes a routed procedure definition can receive or return: BYTE/SBYTE/INTEGER in
  /// AX (the byte forms consume/produce AL while retaining PB's word-sized stack slot), LONG in DX:AX,
  /// SINGLE/DOUBLE/EXT reals in ST(0), and a dynamic-string handle in AX. EXT arguments keep their
  /// native ten-byte TBYTE stack representation. Internal BASIC/PASCAL record parameters are near
  /// pointers in both modes; BYVAL makes a private copy. FIX is admitted on both sides; BCD values and
  /// array values still need routed ABI work.
  /// </summary>
  /// <summary>
  /// Value shapes a BYVAL stack parameter can carry. FIX is special: its call representation is the
  /// scaled i64 CELL, not the numeric value, so the existing qword stack transport is exactly its ABI.
  /// The callee converts that cell through rt_fix_down when the parameter is read.
  /// </summary>
  private static bool IsBackendByValParameterAbiType(PbType type)
    => IsBackendAbiType(type) || type is BcdType
    // A DELEGATE crosses BYVAL as its eight bytes, the same four words the direct emitter pushes.
    // The IR carries it as four i16 arguments rather than one value - eight bytes are not a shape the
    // type lattice has - and the lowering reassembles them into the closure at entry, so the ABI the
    // two paths agree on is the stack bytes, not the SSA form. Only BYVAL: a BYREF delegate would be
    // one pointer word, which the lowering declines rather than guesses at.
    || type is ProcPtrType;

  /// <summary>
  /// Value shapes a FUNCTION result can carry. FIX is admitted here at the OTHER representation from
  /// the one a FIX parameter uses, and the asymmetry is the direct emitter's, not a choice: a FIX
  /// argument crosses as the scaled i64 cell, while the epilogue converts a FIX result through
  /// rt_fixdn and returns the numeric value in ST(0). Matching each side separately is what lets a
  /// routed callee and a direct caller agree.
  /// </summary>
  private static bool IsBackendResultAbiType(PbType type)
    => IsBackendAbiType(type) || type is BcdType
    // A DELEGATE result is the same eight bytes a delegate ARGUMENT is, crossing the other way: the
    // far code pointer in AX:DX and the far environment pointer in BX:CX, which is where the direct
    // emitter's epilogue puts them. The IR carries the closure's ADDRESS and the epilogue places it -
    // see IrFunction.ReturnsClosure.
    || type is ProcPtrType;

  private static bool IsBackendAbiType(PbType type)
    => type is ScalarType { IsFloat: false, ByteSize: 1 or 2 or 4 or 8 }
            or ScalarType { IsFloat: true, ByteSize: 4 or 8 or 10 }
            or StringType;

  /// <summary>
  /// The functions the x86-16 back end will compile in place of the direct codegen (docs/X86-BACKEND.md).
  /// A function qualifies when its ABI shape is supported and its SSA IR fully selects + allocates.
  /// Procedure-local error handling is lowered like the module body's and then wrapped by the machine
  /// ABI preservation pass so a callee cannot overwrite its caller's active handler. The back end OWNS
  /// the whole function via the IR (SSA - no shared memory cells), so it never reads an optimizer-stale
  /// cell; the function is excluded from inlining and the register-parameter convention so its emitted
  /// stack ABI matches the call sites. Gated on the opt-in flag.
  /// </summary>
  /// <summary>Why the module as a whole refused to lower, when it did - see <see cref="RouteMain"/>.</summary>
  private string? _moduleLoweringDecline;

  private Dictionary<ProcedureSymbol, (IrMachineFunction Machine, bool ElideFrame)> BackendProcs() {
    if (this._backendProcs is not null)
      return this._backendProcs;
    this._backendProcs = new(ReferenceEqualityComparer.Instance);
    // A $COMPILE UNIT can be routed. It was excluded along with _allowExternalCalls, and the reason
    // does not hold for procedures: a unit exports its procedures with the STACK convention (they are
    // called from outside, so O0282 never gives them a private one), which is exactly the ABI this back end
    // emits. Imported calls are checked individually after lowering: a linked BASIC/PASCAL
    // declaration crosses a selectable stack ABI, while a missing link input or register convention
    // declines its caller before selection.
    this.PlaceEachProcedureInItsOwnSegment();
    var module = IrLowering.TryLowerModule(model, this._unreachableDeferred, out var moduleDeclinedBecause,
      unwindRecords: !this._isUnit && IrLowering.NeedsUnwindRecords(model));
    this._moduleLoweringDecline = moduleDeclinedBecause;
    if (module is null) {
      // Every procedure in the program goes with it, and each is recorded rather than left out: a
      // whole-module lowering failure costs the same coverage as a procedure-by-procedure one, and
      // a census that only sees the module-level reason cannot say how much it cost.
      foreach (var proc in model.ProcedureList)
        this._backendDeclines.Add((proc.Name, "lowering: " + (moduleDeclinedBecause ?? "the module did not lower to IR")));
      return this._backendProcs;
    }
    this.KeepErrorHandlersInTheMainSegment(module);
    module.Profile = this.Profile;
    this._closedLto = false;
    if (this._isUnit)
      this.CaptureLinkTimeIr(module);
    else if (this.Optimize) {
      if (this.TryClosedLink(module) is { } linked) {
        this._closedLto = true;
        module = linked;
      } else
        this.ImportLinkTimeIr(module);
    }
    this._backendModule = module;
    if (this.ProfileOutput is not null) {
      if (this.SampleProfile)
        this._sampleSites = IrProfileSites.Capture(module);
      else
        this._profileSnapshot = IrDosInstrumentation.Insert(module);
    }

    if (this.Optimize && this.LayoutProfile is { } profile)
      module.Profile = profile;
    module.AllocationSinkingDenied |= this._backendHeapSinkingDenied || this._isUnit || this._allowExternalCalls;
    // Whether the middle end may change a SOURCE procedure's ABI. It may only do so when every call
    // to that procedure is built from THIS module. A $COMPILE UNIT exports its procedures to callers
    // that are not here at all, and a linked object may DECLARE one of ours. Either case means the IR
    // does not own the ABI.
    module.OwnsProcedureAbi = !this._backendAbiRewriteDenied
      && !this._isUnit && (!this._allowExternalCalls || this._closedLto)
      && model.ProcedureList.All(p => p.IsExternal || p.Body is null
        || module.FindFunction(Ir.IrLowering.IrNameOf(p)) is { IsDeclaration: false });
    // The routed selector allocates and zeroes private frame slots from IR. DOS global storage,
    // on the other hand, still has the binder's layout; do not grant ownership of it.
    module.OwnsFrameStorageLayout = module.OwnsProcedureAbi
      && module.ProcedureLoweringDeclines.Count == 0
      && module.Functions.All(function =>
        (!function.IsDeclaration || StorageNarrowing.IsRuntimeName(function.Name)
          || function.Name == "llvm.memset.p0.i32")
        && !StorageNarrowing.HasRawAddressObservation(function));
    // The routed path honours the optimizer flag like every other part of the compiler. Without this
    // a --no-optimize build of a routed function was still fully optimized, which made the two builds
    // of a size comparison ONE build and made "optimizer off means vintage behaviour" - the promise
    // the historic dialects rest on - true only of the functions the back end happened not to take.
    // IrMiddleEndPipeline.Legalize states which passes survive the flag and why each one is not a choice.
    // O0057 proves the narrower representation; the smallest cell worth materializing is a backend
    // decision. A 386 keeps a LONG in a dword register, so narrowing it to a word costs a partial
    // register there rather than saving anything; only a 16-bit target profits from word storage.
    var narrowestStorageBits = this.Has32BitCpu ? 32 : 16;
    var definedBefore = module.Functions.Where(f => !f.IsDeclaration).Select(f => f.Name).ToList();
    this._layoutOutliningActive = this.CanTrialLayoutOutlining;
    IrMiddleEndPipeline.RunNativeModule(module,
      optimize: this.Optimize,
      optimizeForSpeed: this.OptimizeSpeed,
      optimizeForSize: this.OptimizeSize,
      arithmeticCostModel: this.SelectionCost,
      minimumIntegerStorageBits: narrowestStorageBits,
      recoverIntegerArithmetic: true,
      targetCost: this.Cost,
      packedVectorBytes: this._rt.Target.PackedIntegerWidthBytes,
      packVideoStores: model.PackVideoStores,
      pointerBits: 16,
      minimumWordZeroFillBytes: this._rt.Target.HasSse ? this.SelectionCost?.NonTemporalStoreThresholdBytes : null,
      legalizeQwords: true, enableWordFill: true,
      enableSwar: true,
      enableTrivialIoLowering: !model.FastVideo,
      nativeX87LookupTables: true,
      placeHotLiterals: module.OwnsProcedureAbi && LiteralPoolPlacement.CanPlace(module),
      deferColdOutlining: this._layoutOutliningActive);
    // O0286: a numeric READ parses its DATA item in place through the DOS runtime's rt_val_mem. A unit
    // keeps the portable copy-and-parse; nothing here proves where its IR ends up.
    if (this.Optimize && !this.OptimizeSize && !this._isUnit && StringAllocationElimination.RunDataValues(module) > 0)
      this._rt.EmitInPlaceValue = true;

    if (this._closedLto)
      foreach (var global in module.Globals.Where(global => DosIrLink.IsImportedCell(global) && global.HasNoUsers).ToArray())
        module.RemoveGlobal(global);
    if (this._layoutOutliningActive)
      this.PrepareLayoutOutlining(module);

    // The production DOS path used to call the per-function machine helpers directly here. Those
    // helpers deliberately support focused tests and therefore cannot verify a module boundary; the
    // result was transformed SSA being selected as if it were Low IR. Establish the same explicit,
    // verifier-backed boundaries IrBackendModule uses before any target-specific selection occurs.
    if (!module.TryAdvanceRepresentationStage(IrRepresentationStage.OptimizedSsa, out var optimizedStageError))
      return DeclineModuleBoundary("optimized SSA: " + (optimizedStageError ?? "the boundary could not be established"));
    if (!IrLowIrLegalization.TryLegalize(module, out var lowIrErrors))
      return DeclineModuleBoundary("Low IR: " + string.Join("; ", lowIrErrors));

    // The definitions the pipeline's whole-program DCE removed: nothing reaches them, so they are not
    // emitted. The code generator only reads the answer; the decision is IrMiddleEndPipeline's.
    var eliminatedByGlobalDce = definedBefore.Where(name => module.FindFunction(name) is null)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);
    this._eliminatedProcedures = new(
      model.ProcedureList.Where(proc => eliminatedByGlobalDce.Contains(Ir.IrLowering.IrNameOf(proc))),
      ReferenceEqualityComparer.Instance);

    // O0284 on native x86 uses ABI-preserving entry thunks. The source-visible procedures keep their
    // original signatures while private helpers carry the one varying context parameter.
    // SIZE can create ABI-preserving thunks during routing; keep their convention numeric.
    this._returnedConditions = this.Optimize && this.OptimizeSpeed && !this.OptimizeSize
      ? ReturnedConditionPlan.Build(module) : null;
    this.PrepareBackendSemanticMerges(module);

    var byName = new Dictionary<string, IrFunction>(System.StringComparer.OrdinalIgnoreCase);
    foreach (var f in module.Functions)
      if (!f.IsDeclaration)
        byName[f.Name] = f;

    // Middle-end generated definitions have no ProcedureSymbol. Select/allocate them from their IR
    // signature and definition ABI now; source/generated call-graph pruning below decides whether the
    // provisional bodies form one closed native call graph.
    this.PrepareBackendGenerated(module);

    var candidates = new List<(ProcedureSymbol Proc, IrFunction Fn, X86MachineFunction Machine)>();
    foreach (var proc in model.ProcedureList) {
      var irName = Ir.IrLowering.IrNameOf(proc);
      if (eliminatedByGlobalDce.Contains(irName))
        continue; // intentionally absent: IR whole-program reachability proved it dead

      // The filter admits a SHAPE the ABI can express; whether the body can be compiled at all is the
      // selector's question, and it declines what it cannot do. It used to demand a signed 16-bit
      // function with signed 16-bit parameters - the truth when the back end knew only integers. It
      // now returns LONGs in DX:AX and reals on ST(0), and a SUB returns nothing.
      //
      // A local ARRAY used to keep a procedure out. The exclusion was bought by CODEGEN.BAS printing
      // "accumulate-32283" where the direct emitter prints "accumulate 3", and it was blamed on the
      // frame layout - but the frame was never the problem. Two real defects were: a multi-slot
      // alloca pointed at the TOP of its block rather than the bottom, so element 0 sat at the block's
      // high end and every later one climbed out of the frame (see InstructionSelector.SelectAlloca);
      // and the routed prologue never zeroed the frame, which PB requires and the direct path does
      // with REP STOSW (see the x86 production emitter). Both are fixed, both show only on an array -
      // a scalar is one slot and is written before it is read - and the whole corpus now agrees.
      // Dynamic strings use one-word handles too. Their ownership transfers and releases are made
      // explicit by IrLowering, so the selector sees the same ordinary pointer load/store/call shapes
      // it already handles rather than having to invent a second lifetime model.
      //
      // Every one of these rejections is RECORDED rather than merely skipped. Production routing is
      // mandatory, so a skipped procedure is a compile failure and belongs in the same census as a
      // selection decline - see BackendFilterReason.
      if (proc.IsExternal || proc.Body is null)
        continue;
      if (BackendFilterReason(proc) is { } filtered) {
        this._backendDeclines.Add((proc.Name, filtered));
        continue;
      }
      // ...by the IR NAME, which is the source one for all but an overload. Asking by the source name
      // found the FIRST overload's function for every one of them, which is the same body emitted
      // under several labels rather than a decline.
      if (!byName.TryGetValue(Ir.IrLowering.IrNameOf(proc), out var irFn)) {
        this._backendDeclines.Add((proc.Name, module.ProcedureLoweringDeclines.TryGetValue(Ir.IrLowering.IrNameOf(proc), out var loweringWhy)
          ? "lowering: " + loweringWhy
          : "lowering: the IR module has no defined function of this name"));
        continue;
      }
      if (this.ExternalCalleeDecline(irFn) is { } externalDecline) {
        this._backendDeclines.Add((proc.Name, externalDecline));
        continue;
      }
      if (!this.DataGlobalsResolve(irFn, out var unaddressable)) {
        this._backendDeclines.Add((proc.Name, this.UnaddressableGlobal(unaddressable)));
        continue;
      }
      // A rewritten signature makes the IR the only description of this frame, so it takes the same
      // definition layout a generated body does. Asked HERE, where failing to express one is still a
      // decline that costs one procedure: by emission time the offsets array is simply indexed.
      if (irFn.SignatureRewritten) {
        if (!X86CallAbi.TryDefinitionStackLayout(irFn, out var rewrittenLayout, out var layoutDecline)) {
          this._backendDeclines.Add((proc.Name,
            "filter: " + (layoutDecline ?? "the rewritten IR signature has no routed stack layout")));
          continue;
        }
        (this._backendRewrittenFrames ??= new(ReferenceEqualityComparer.Instance))[proc] = rewrittenLayout;
      }
      if (!IrMachinePipeline.TrySelectFunction(irFn, this.SelectionTarget, out var mfn, out var selectionError)) {
        this._backendDeclines.Add((proc.Name, selectionError ?? "selection: unknown"));
        continue;
      }
      // The handler itself is already machine IR at this point. What a procedure adds over main is
      // one invocation-level ABI promise: whatever handler triple its caller had armed must be back
      // when the procedure returns. Add that save/restore before scheduling and allocation so its
      // frame slot and scratch registers participate in the ordinary machine analyses.
      if (ContainsErrorHandling(proc.Body!))
        ProcedureErrorHandlerPreservation.Run(mfn!);
      if (UndefinedRuntimeCallee(mfn!) is { } undefined) {
        this._backendDeclines.Add((proc.Name, $"routing: calls '{undefined}', which the DOS runtime does not define"));
        continue;
      }
      candidates.Add((proc, irFn, mfn!));
    }

    Dictionary<ProcedureSymbol, (IrMachineFunction Machine, bool ElideFrame)> DeclineModuleBoundary(string reason) {
      this._moduleLoweringDecline = reason;
      this._backendModule = null;
      foreach (var proc in model.ProcedureList)
        if (!proc.IsExternal && proc.Body is not null)
          this._backendDeclines.Add((proc.Name, "lowering: " + reason));
      return this._backendProcs;
    }

    // A selected function may CALL another procedure, and the two sides have to agree on the ABI.
    // Every convention is represented on IrCall and selected from X86CallAbi; O0282 respecifies a
    // private one on a definition and all of its call sites together. Generated definitions take part
    // in the same reachability set: if a source caller was rebound to an O0283 clone, that clone is
    // its real ABI partner, and a caller whose callee has no definition cannot be emitted at all.
    // Drop every candidate that calls something not routed, to a fixpoint: dropping one strands its
    // own callers. Run TWICE, because the set shrinks twice: selection decides the first membership
    // and ALLOCATION decides the second.
    void PruneStrandedCallers<T>(List<T> set, System.Func<T, ProcedureSymbol> procOf, System.Func<T, IrFunction> fnOf) {
      var routable = set.Select(c => Ir.IrLowering.IrNameOf(procOf(c))).ToHashSet(System.StringComparer.OrdinalIgnoreCase);
      routable.UnionWith(this.BackendSemanticMergeNames);
      routable.UnionWith(this.BackendGeneratedNames);
      for (var changed = true; changed;) {
        changed = false;
        for (var i = set.Count - 1; i >= 0; --i) {
          if (CalleeNames(fnOf(set[i])).FirstOrDefault(name => !routable.Contains(name)) is not { } stranded)
            continue;
          this._backendDeclines.Add((procOf(set[i]).Name, $"routing: calls '{stranded}', which is not routed"));
          routable.Remove(Ir.IrLowering.IrNameOf(procOf(set[i])));
          set.RemoveAt(i);
          changed = true;
        }
      }
    }

    PruneStrandedCallers(candidates, c => c.Proc, c => c.Fn);

    // ...and again after allocation. A callee that SELECTED and then failed to allocate leaves the
    // set here, and the pass above has already counted it as routable: its callers stayed routed
    // pointing at a label nothing would ever bind, and the failure surfaced at EMISSION as a broken
    // invariant that ended the whole compilation. `Shifted 3 : Shifted 5` under $OPTIMIZE SPEED is
    // the case.
    var allocated = new List<(ProcedureSymbol Proc, IrFunction Fn, IrMachineFunction Machine)>();
    foreach (var (proc, irFn, mfn) in candidates) {
      if (!IrMachinePipeline.TryAllocateFunction(irFn, mfn, this.SelectionTarget, out var machineProduct, out var allocationError)) {
        this._backendDeclines.Add((proc.Name, allocationError ?? "allocation: unknown"));
        continue;                                 // a value live across a CALL has no register - decline
      }
      allocated.Add((proc, irFn, machineProduct!));
    }

    PruneStrandedCallers(allocated, a => a.Proc, a => a.Fn);

    foreach (var (proc, irFn, machine) in allocated)
      // O0070 is optimizer-gated here, after the last middle-end sweep. The IR proof deliberately
      // says nothing about the ABI or future spills; hosted target machine emission re-checks both against the final
      // machine function before actually omitting BP.
      this._backendProcs[proc] = (machine,
        this.Optimize && FrameElision.IsCandidate(irFn));

    // An allocation failure can strand a source caller, and a removed source callee can strand an
    // O0284 helper. Conversely removing that helper strands its entry thunks. An O0283 generated
    // definition is stranded by the same edges, in both directions: it needs its source definition and
    // every defined callee routed, and dropping it strands whichever caller was rebound onto it.
    // Settle all three sets together, one round catching the reverse edge of the last.
    for (var changed = true; changed;) {
      changed = this.PruneBackendSemanticMerges();
      foreach (var (proc, fn, _) in candidates)
        if (this._backendProcs.ContainsKey(proc)
            && CalleeNames(fn).FirstOrDefault(name => !this.BackendNameIsRouted(name)) is { } stranded) {
          this._backendDeclines.Add((proc.Name, $"routing: calls '{stranded}', which is not routed"));
          this._backendProcs.Remove(proc);
          changed = true;
        }
      changed |= this.PruneBackendGenerated(module);
    }

    return this._backendProcs;
  }

  /// <summary>
  /// The module body, compiled by the x86-16 back end - the step from "the back end compiles some
  /// functions" to "the back end compiles a whole program". It is the same pipeline every routed
  /// procedure goes through, with three differences that all follow from main not being a procedure:
  /// it takes no arguments, it has no caller to RET to (it falls into the runtime's exit), and it is
  /// not in <c>ProcedureList</c>, so the routing has to look it up by name.
  ///
  /// Everything it calls must itself be routed or be an external import: a routed definition is the
  /// only one there is. CHAIN no longer disqualifies main: the IR lowers both halves of
  /// the handoff - LowerChain streams the COMMON block out, LowerChainCommonLoad absorbs it at the head
  /// of the body - and the filter that refused it only ever matched a TOP-LEVEL ChainStmt, so a CHAIN
  /// inside an IF was already routing and passing BackendChainTests.
  /// </summary>
  private IrMachineFunction? BackendMain() {
    if (this._backendMainKnown)
      return this._backendMain;
    var answer = this.RouteMain();
    // The DATA invariant, checked where the last routing decision has been taken and not before.
    // BackendOwnsData grants the pool optimistically when more than one function reads from it,
    // because whether they all route is not knowable until selection and allocation have had their
    // say - and refusing in advance is what used to decline the very functions whose declining was
    // the only conflict. If the readers ended up SPLIT, the whole routing is decided again with the
    // pool left to the direct emitter, which is the state that was assumed before. Nothing has been
    // emitted at this point: the routing resolves data cells in probe mode, and the labels and bytes
    // are minted by DataCellOf during emission, which happens after this returns.
    // The same bargain is struck for a SHARED dynamic array's descriptor, and it is checked here for
    // the same reason: the routed cells and the direct emitter's packed block are two descriptions of
    // one array, so a split set of users would have a REDIM on one side and a UBOUND on the other.
    var dataSplit = !this._backendDataOwnershipDenied && !this.DataReadersRouteTogether();
    var dynSplit = !this._backendDynArrayOwnershipDenied && !this.SharedDynArrayUsersRouteTogether();
    // ...and the same bargain for a rewritten source ABI, granted optimistically for the same reason:
    // whether every caller of one routed cannot be known until every caller has been decided, and the
    // module body is decided last of all.
    var abiSplit = !this._backendAbiRewriteDenied && !this.RewrittenSignaturesRouteTogether();
    var heapSplit = !this._backendHeapSinkingDenied && this._backendModule is { HasSunkAllocations: true }
      && (this._backendMain is null || model.ProcedureList.Any(proc => !proc.IsExternal && proc.Body is not null
        && !this._eliminatedProcedures.Contains(proc) && this._backendProcs?.ContainsKey(proc) != true));
    if (!dataSplit && !dynSplit && !abiSplit && !heapSplit)
      return answer;
    // A second routing attempt can itself decline a body; do not make a new closed-heap claim.
    this._backendHeapSinkingDenied = true;
    this._backendDataOwnershipDenied |= dataSplit;
    this._backendDynArrayOwnershipDenied |= dynSplit;
    this._backendAbiRewriteDenied |= abiSplit;
    this._backendProcs = null;
    this._backendRewrittenFrames = null;
    this._returnedConditions = null;
    this.ResetBackendGenerated();
    this._backendModule = null;
    this._backendMain = null;
    this.ResetBackendSemanticMerges();
    this._earlierRoutingDeclines.AddRange(this._backendDeclines);
    this._firstRoutingDeclines = [.. this._backendDeclines];
    this._backendDeclines.Clear();
    return this.RouteMain();
  }

  /// <summary>
  /// Whether a rewritten SOURCE signature, if there is one, ended up emitted together with everything
  /// that could still call it.
  ///
  /// <para>
  /// Such a callee's frame is described by the IR and by nothing else. A caller the direct emitter
  /// owns builds its call from the source declaration instead, so it pushes parameters the callee no
  /// longer has and the callee's <c>RET n</c> releases bytes nobody put there. The two can only be
  /// emitted together, and if they were not, the whole routing is decided again with the rewrites
  /// denied - which is the state the pipeline has when <see cref="IrModule.OwnsProcedureAbi"/> is off.
  /// </para>
  /// <para>
  /// The caller set is "every body in the program", not the calls the module still shows. The IR's own
  /// inliner absorbs a call and the module then has no record of it, while the direct emitter - which
  /// never inlines a routed callee, and whose budget is its own - still emits that call from the
  /// source tree. Reading the callers off the module would therefore miss exactly the caller that
  /// matters. Being wrong here is a silent miscompile; being conservative costs one re-decision.
  /// </para>
  /// <para>
  /// A rewritten GENERATED definition asks nothing of this. Nothing outside the IR can name it, and
  /// its frame already comes from its IR signature - see CodeGenerator.BackendGenerated.cs, which
  /// also owns the rule that a CLONE routes only alongside the body it was copied from.
  /// </para>
  /// </summary>
  private bool RewrittenSignaturesRouteTogether() {
    if (this._backendModule is null || this._backendProcs is null)
      return true;
    if (this._returnedConditions is not { Count: > 0 }
        && !model.ProcedureList.Any(proc => !proc.IsExternal && proc.Body is not null
          && this._backendModule.FindFunction(Ir.IrLowering.IrNameOf(proc)) is { IsDeclaration: false } function
          && (function.SignatureRewritten || function.PrivateReturnCondition is not null)))
      return true;
    return this._backendMain is not null
      && model.ProcedureList.All(proc => proc.IsExternal || proc.Body is null
        || this._backendProcs.ContainsKey(proc));
  }

  /// <summary>
  /// Whether every function that reads DATA reached the same side. A reader left on the direct
  /// emitter alongside a routed one is two cursors over one program: the IR's is an index into its
  /// own blob and <c>rt_dataptr</c> is an absolute pointer, so each would advance a cell the other
  /// never consults.
  /// </summary>
  /// <summary>
  /// The procedures the pipeline's whole-program DCE removed. Nothing reaches them and neither side
  /// emits them, so they are no side's user of anything - the ownership checks below skip them, and so
  /// does the routing census.
  /// </summary>
  private HashSet<ProcedureSymbol> _eliminatedProcedures = new(ReferenceEqualityComparer.Instance);

  private bool DataReadersRouteTogether() {
    if (this._backendProcs is null)
      return true;
    var routed = 0;
    var direct = 0;
    if (ContainsDataRead(model.MainBody)) {
      if (this._backendMain is null)
        ++direct;
      else
        ++routed;
    }
    foreach (var proc in model.ProcedureList) {
      if (proc.Body is not { } body || !ContainsDataRead(body) || this._eliminatedProcedures.Contains(proc))
        continue;
      if (this._backendProcs.ContainsKey(proc))
        ++routed;
      else
        ++direct;
    }
    return routed == 0 || direct == 0;
  }

  private IrMachineFunction? RouteMain() {
    this._backendMainKnown = true;
    var routed = this.BackendProcs();               // also lowers the module and fills _backendModule
    // Error handling in main is selected inline just like it is in a procedure. The only difference
    // is the procedure boundary: ProcedureErrorHandlerPreservation saves/restores the caller's handler
    // triple there, while main has no caller and therefore needs no wrapper.
    // The module body's own filter, recorded for the same reason a procedure's is: 161/161 owned
    // bodies is a claim about the bodies the routing ATTEMPTED, and a main that calls an unrouted
    // procedure inherits every blind spot the procedure filter has.
    // A $COMPILE UNIT has no module body, so there is nothing here to route and nothing declined.
    // This used to record ("main", "filter: ...") anyway - a decline for a body that does not exist,
    // in the list the rest of the compiler reads as "what the back end refused" - and two fixtures
    // were filtering "main" back out of it to see the real ones.
    if (this._isUnit)
      return null;
    if (this._backendModule is null)
      // Say WHY. This read "the module did not lower to IR" for as long as it existed, and the
      // reason was sitting in a local one call away: TryLowerModule records the construct it refused
      // on. Over the whole corpus that literal accounted for 3596 of the declines a trial deletion of
      // the direct emitter turned up - a single unhelpful string standing in for every real cause,
      // which is why the list looked like one enormous problem instead of a handful of named ones.
      return this.DeclineMain("lowering: "
        + (this._moduleLoweringDecline ?? "the module did not lower to IR"));
    if (this._backendModule.FindFunction("main") is not { IsDeclaration: false } main)
      return this.DeclineMain("lowering: the IR module has no main");
    if (CalleeNames(main).FirstOrDefault(name => !this.BackendNameIsRouted(name)) is { } stranded)
      return this.DeclineMain($"routing: calls '{stranded}', which is not routed");
    if (this.ExternalCalleeDecline(main) is { } externalDecline)
      return this.DeclineMain(externalDecline);
    if (!this.DataGlobalsResolve(main, out var unaddressable))
      return this.DeclineMain(this.UnaddressableGlobal(unaddressable));
    if (!IrMachinePipeline.TryLowerFunction(main, this.SelectionTarget,
        out var machineProduct, out var declineReason))
      return this.DeclineMain(declineReason ?? "unknown machine lowering failure");
    if (UndefinedRuntimeCallee(machineProduct!.Function) is { } undefined)
      return this.DeclineMain($"routing: calls '{undefined}', which the DOS runtime does not define");
    return this._backendMain = machineProduct;
  }

  /// <summary>Records why the module body was not routed and answers "not routed", in one expression.</summary>
  private IrMachineFunction? DeclineMain(string reason) {
    this._backendDeclines.Add(("main", reason));
    return null;
  }

  /// <summary>
  /// Every procedure the IR lowering produced that the back end did NOT route, with the reason the
  /// routing itself gave - "filter: ..." for a shape never offered to the selector, "selection: ..."
  /// for one the selector refused, "allocation: ..." for one that selected without allocating, and
  /// "routing: ..." for one stranded by a callee or an unaddressable symbol. The module body appears
  /// as <c>main</c>.
  ///
  /// <para>
  /// This exists so a coverage census can be a report of the PRODUCTION decision instead of a second
  /// implementation of it. A census that re-derives the routing rule measures the rule it re-derived,
  /// which is how "262/262 functions selected" came to be quoted for a back end that never attempted
  /// a QUAD, a BYTE or a string parameter at all.
  /// </para>
  /// </summary>
  public IReadOnlyList<(string Name, string Reason)> BackendDeclines {
    get {
      _ = this.BackendProcs();
      _ = this.BackendMain();
      return this._backendDeclines;
    }
  }

  /// <summary>Emits the module body from the back end, ending in the implicit END the direct path also emits.</summary>
  private void EmitBackendMain() {
    var machine = this._backendMain!;
    var layoutStart = this.BeginLayoutCaller();
    X86ProductionEmitter.EmitFunction(this._asm, machine, [], 0, this.CalleeLabel, this.DataCellOf,
      asm => {
        asm.Mov(Asm.Reg.AL, (Asm.Imm)0);
        asm.Jmp(this._rt.Exit);
      }, alignLoops: this.Optimize && this.Cost.AlignHotLoops, emitInlineAsm: this.EmitRoutedInlineAsm,
      observeBlock: this.SampleObserver(this._backendModule?.FindFunction("main")),
      deferShutdown: this.ShutdownFragmentSink, afterBlock: this.HotLiteralPoolsAfter(machine),
      far: this.FarCallsFor(0, procedure: false));
    this.EndLayoutCaller("main", layoutStart);
    this._backendEmittedNames.Add("main");
    this.EmitBackendSemanticMerges();
    this.EmitBackendGeneratedFunctions();
  }

  /// <summary>
  /// The cost model the instruction selector may spend bytes against, or null to keep the compact
  /// form. It is handed over only under <c>$OPTIMIZE SPEED</c>, which is the same gate the direct
  /// emitter's own byte-for-cycles trades sit behind: the two paths emit into one image and must make
  /// the same trade, or the objective would mean one thing for a routed procedure and another for its
  /// neighbour.
  /// </summary>
  private TargetCost? SelectionCost => this.Optimize && this.OptimizeSpeed ? this.Cost : null;

  private Asm.Label? _irDataPool;
  private Asm.Label? _irDataCursor;
  private byte[]? _irDataBytes;
  private readonly Dictionary<string, (Asm.Label Label, byte[] Bytes)> _irLookupTables = new(StringComparer.Ordinal);

  private readonly Dictionary<string, Asm.Label> _frameTables = new(StringComparer.Ordinal);

  /// <summary>O0287's DS staging block, minted on demand together with the byte count it asked for.</summary>
  private Asm.Label? _irPrintBuf;
  private int _irPrintBufBytes;
  private readonly Dictionary<string, (Asm.Label Label, int Bytes)> _irEventCells = new(StringComparer.Ordinal);

  /// <summary>
  /// Emits the IR's DATA pool and read cursor, when a routed function asked for them. The cursor is
  /// a DWORD because the IR types it i32 and reads it back at that width; it starts at zero, which
  /// is the INDEX of the first item rather than an address.
  /// </summary>
  private void EmitBackendDataPool(Asm.Assembler asm) {
    // One dword per shared dynamic-array descriptor field: the far pointer is a segment/offset pair
    // and both the lower bound and the extent are 32-bit, which is what the IR loads and stores
    // through them. Zeroed, because an unallocated array's descriptor reads as a null block and the
    // bounds are written before any read of them.
    foreach (var (_, label) in this._irDynCells.OrderBy(e => e.Key, System.StringComparer.Ordinal)) {
      asm.Align(2);
      asm.MarkLabel(label);
      asm.Dw(0);
      asm.Dw(0);
    }
    foreach (var (_, cell) in this._irEventCells.OrderBy(e => e.Key, StringComparer.Ordinal)) {
      asm.Align(2);
      asm.MarkLabel(cell.Label);
      asm.Db(new byte[cell.Bytes]);
    }
    if (this._irDataCursor is { } cursor) {
      asm.Align(2);
      asm.MarkLabel(cursor);
      asm.Dw(0);
      asm.Dw(0);
    }
    if (this._irDataPool is { } pool) {
      asm.Align(2);
      asm.MarkLabel(pool);
      asm.Db(this._irDataBytes ?? []);
    }
    foreach (var (_, table) in this._irLookupTables.OrderBy(item => item.Key, StringComparer.Ordinal)) {
      asm.Align(2);
      asm.MarkLabel(table.Label);
      asm.Db(table.Bytes);
    }
    foreach (var (name, label) in this._frameTables) {
      asm.Align(2);
      asm.MarkLabel(label);
      foreach (var entry in name[MachineEmitter.FrameTablePrefix.Length..].Split(MachineEmitter.FrameTableSeparator))
        if (short.TryParse(entry, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var offset))
          asm.Dw((ushort)offset);
        else
          asm.Dw(this.CalleeLabel(entry)!);
      asm.Dw(0);
    }
    // O0287 copies a finished frame object here and prints it in the same breath, so nothing reads
    // the block before it is written; zeroed only because BSS has to be some byte.
    if (this._irPrintBuf is { } printBuf) {
      asm.Align(2);
      asm.MarkLabel(printBuf);
      asm.Db(new byte[this._irPrintBufBytes]);
    }
  }

  /// <summary>
  /// Whether the back end may own the DATA pool. The two paths keep SEPARATE pools and cursors - the
  /// IR's cursor is an INDEX into its own blob and the direct emitter's <c>rt_dataptr</c> is an
  /// absolute pointer into <c>rt_datapool</c> - so what must never happen is a program reading
  /// through BOTH: one advances while the other is consulted.
  ///
  /// <para>
  /// The rule is therefore about how many FUNCTIONS read DATA, not about which ones. With at most
  /// one reader in the whole program there is nothing to disagree with: the reader either routes and
  /// uses the IR's pair, or it does not and the IR's pair is never referenced, in which case the
  /// codegen never even mints the labels (<see cref="ResolveDataCell"/> materializes them lazily, and
  /// only for a routed reference).
  /// </para>
  /// <para>
  /// This used to be "no PROCEDURE reads DATA", which is the same rule for the case where main is the
  /// only reader and a self-defeating one everywhere else: a <c>SUB</c> containing a <c>READ</c> made
  /// <c>.data_cursor</c> unaddressable, which declined the SUB, which was the only reason the pools
  /// could have disagreed. Both the SUB and the module body were lost to a conflict neither would
  /// have had.
  /// </para>
  /// <para>
  /// With TWO or more readers the answer is granted OPTIMISTICALLY, because it cannot be taken here:
  /// it has to hold for every reader after selection and allocation have had their say, and this
  /// question is asked before them. <see cref="DataReadersRouteTogether"/> checks it once the last
  /// decision is in, and a split routing is decided again with this denied - which is the state the
  /// old rule assumed in advance.
  /// </para>
  /// </summary>
  private bool BackendOwnsData() => !this._backendDataOwnershipDenied;

  /// <summary>The IR's descriptor cells for shared dynamic arrays, one per field, minted on demand.</summary>
  private readonly Dictionary<string, Asm.Label> _irDynCells = new(System.StringComparer.Ordinal);

  /// <summary>
  /// Whether the routed path may keep its own descriptors for shared dynamic arrays - granted
  /// optimistically and withdrawn if the users turn out to be split. See
  /// <see cref="SharedDynArrayUsersRouteTogether"/>.
  /// </summary>
  private bool BackendOwnsSharedDynArrays() => !this._backendDynArrayOwnershipDenied;

  /// <summary>
  /// Set when a first routing pass left the users of a shared dynamic array split, so the second must
  /// leave its descriptor to the direct emitter. Moves only from false to true, which bounds the
  /// re-decision at one repeat.
  /// </summary>
  private bool _backendDynArrayOwnershipDenied;

  /// <summary>
  /// Whether every reader of every SHARED dynamic array ended up on the same side of the routing.
  ///
  /// <para>
  /// The routed descriptor is the IR's own cells (<c>.dyn.g.a.data</c> and friends) and the direct
  /// emitter's is its packed block; each is written by the code that allocates through it. A routed
  /// <c>REDIM</c> and a directly emitted <c>UBOUND</c> would therefore consult different descriptions
  /// of the same array, which is the very defect the old unconditional decline was protecting
  /// against - so a split set is refused here and the whole array goes back to the direct emitter.
  /// </para>
  /// <para>
  /// It is asked AFTER selection and allocation, because until those have had their say there is no
  /// answer: a function can still be dropped for a reason that has nothing to do with arrays.
  /// </para>
  /// </summary>
  private bool SharedDynArrayUsersRouteTogether() {
    if (this._backendProcs is null)
      return true;
    foreach (var symbol in model.ModuleVariables.Values) {
      if (symbol.Type is not ArrayType { IsDynamic: true })
        continue;
      var routed = 0;
      var direct = 0;
      string? firstDirect = null;
      if (ReferencesVariable(model.MainBody, symbol.Name)) {
        if (this._backendMain is null) {
          ++direct;
          firstDirect = "the module body";
        } else
          ++routed;
      }
      // A procedure that RECEIVES the array is a user of it too, and naming is blind to that: the
      // callee refers to its own parameter, so a name walk over its body never mentions the array.
      // DIFF124 is the case - a directly-emitted SUB REDIMs its array parameter, which rewrites the
      // DIRECT descriptor, while a routed module body reads its own .dyn cells and still answers the
      // old bound. Both halves ran, neither faulted, and the program printed a stale number.
      var receivers = this.ProceduresReceiving(symbol.Name);
      foreach (var proc in model.ProcedureList) {
        if (proc.Body is not { } body || (!ReferencesVariable(body, symbol.Name) && !receivers.Contains(proc))
            || this._eliminatedProcedures.Contains(proc))
          continue;
        if (this._backendProcs.ContainsKey(proc))
          ++routed;
        else {
          ++direct;
          firstDirect ??= proc.Name;
        }
      }
      if (routed > 0 && direct > 0) {
        // Remember WHY, because the decline this produces on the next pass names only the cell -
        // "global '.dyn.g.X.lo0' has no cell the emitter can address" - and that reads as a missing
        // feature rather than as a consequence. It is a consequence, and of one nameable procedure:
        // the routing has to be re-run before the array is refused, so by the time anything declines
        // for it the reason the FIRST pass split is gone. It took a hand-instrumented build to learn
        // that eight GIF procedures were waiting on one that could not lower a header field.
        this._backendDynArraySplit = $"{symbol.Name} is used from both paths - {firstDirect} did not route";
        return false;
      }
    }
    return true;
  }

  /// <summary>
  /// Which shared dynamic array was found split across the two paths, and the first user that was not
  /// routed - null until <see cref="SharedDynArrayUsersRouteTogether"/> has refused one.
  /// </summary>
  private string? _backendDynArraySplit;

  /// <summary>
  /// The declines of the first routing when it was decided again (#967). The second routing hands the
  /// split arrays to the direct emitter, so a procedure that declined for a reason of its own the first
  /// time declines the second time only as a consequence - and its own reason is the work item.
  /// </summary>
  private List<(string Name, string Reason)> _firstRoutingDeclines = [];

  /// <summary>
  /// Why a global has no cell, said in terms somebody can act on. A <c>.dyn.g.*</c> name is a SHARED
  /// dynamic array's descriptor, and it is unaddressable for exactly one reason: the array's users are
  /// split across the two paths, so the descriptor was handed back to the direct emitter whole rather
  /// than letting a routed REDIM and a directly emitted UBOUND consult two descriptions of one array.
  /// Naming only the cell reads as a missing feature; it is a CONSEQUENCE, and of one procedure.
  /// </summary>
  private string UnaddressableGlobal(string? name)
    => name is not null && name.StartsWith(".dyn.g.", System.StringComparison.Ordinal)
        && this._backendDynArraySplit is { } split
      ? $"routing: the shared dynamic array behind '{name}' is the direct emitter's - {split}"
      : $"routing: global '{name}' has no cell the emitter can address";


  /// <summary>
  /// The procedures <paramref name="name"/> is passed to as a whole-array argument, anywhere in the
  /// program. They reach the array through a parameter rather than by name, so
  /// <see cref="ReferencesVariable"/> cannot see them, and an ownership question asked only by name
  /// counts them as non-users - which is how a directly-emitted callee came to rewrite a descriptor
  /// its routed caller was not reading.
  /// </summary>
  private HashSet<ProcedureSymbol> ProceduresReceiving(string name) {
    var receivers = new HashSet<ProcedureSymbol>(ReferenceEqualityComparer.Instance);
    foreach (var body in AllBodies(model))
      foreach (var node in AstWalker.DescendantNodes(body)) {
        var (arguments, site) = node switch {
          Syntax.Ast.CallStmt call => ((IReadOnlyList<Syntax.Ast.Expression>?)call.Arguments, (object)call),
          Syntax.Ast.CallOrIndexExpr call => (call.Arguments, call),
          _ => (null, null!),
        };
        if (arguments is null || !model.CallBindings.TryGetValue(site, out var callee))
          continue;
        foreach (var argument in arguments)
          if (NamesWholeArray(argument, name)) {
            receivers.Add(callee);
            break;
          }
      }
    return receivers;
  }

  /// <summary>The whole-array argument spelling: the bare name, or the name with an empty subscript list.</summary>
  private static bool NamesWholeArray(Syntax.Ast.Expression argument, string name) => argument switch {
    Syntax.Ast.NameExpr n => n.Name.Equals(name, System.StringComparison.OrdinalIgnoreCase),
    Syntax.Ast.CallOrIndexExpr { Arguments.Count: 0 } c => c.Name.Equals(name, System.StringComparison.OrdinalIgnoreCase),
    _ => false,
  };

  private static IEnumerable<IReadOnlyList<Syntax.Ast.Statement>> AllBodies(SemanticModel model) {
    yield return model.MainBody;
    foreach (var proc in model.ProcedureList)
      if (proc.Body is { } body)
        yield return body;
  }

  /// <summary>
  /// Whether a statement list names <paramref name="name"/> anywhere inside it, at any nesting depth.
  ///
  /// It walks with <see cref="AstWalker.DescendantNodes"/> rather than naming the compound
  /// statements to descend into, for the reason <see cref="ContainsDataRead"/> records: a hand-written
  /// walk knew about IF, FOR, DO and SELECT and therefore not about TRY, and the one answer that turns
  /// a guard like this into a miscompile is a false "not used here".
  /// </summary>
  private static bool ReferencesVariable(IReadOnlyList<Syntax.Ast.Statement> body, string name) {
    bool Names(object node) => node switch {
      Syntax.Ast.NameExpr n => n.Name.Equals(name, System.StringComparison.OrdinalIgnoreCase),
      Syntax.Ast.CallOrIndexExpr c => c.Name.Equals(name, System.StringComparison.OrdinalIgnoreCase),
      // ERASE needs no case of its own: it holds its arrays as NameExpr, which the walk already sees.
      Syntax.Ast.DimStmt d => d.Variables.Any(v => v.Name.Equals(name, System.StringComparison.OrdinalIgnoreCase)),
      _ => false,
    };
    return body.Any(statement => Names(statement) || AstWalker.DescendantNodes(statement).Any(Names));
  }

  /// <summary>
  /// Set when a first routing pass left the DATA readers split, so the second must leave the pool to
  /// the direct emitter. It only ever moves from false to true, which is what bounds the re-decision
  /// at one repeat.
  /// </summary>
  private bool _backendDataOwnershipDenied;

  /// <summary>
  /// Whether a statement list contains a <c>READ</c> or <c>RESTORE</c> anywhere inside it, at any
  /// nesting depth. It walks with <see cref="AstWalker.DescendantNodes"/> rather than by naming
  /// the compound statements it should descend into: the hand-written version knew about IF, FOR,
  /// DO and SELECT and therefore not about TRY, and a <c>READ</c> inside a <c>TRY</c> block read as a
  /// body with no DATA in it - which is the one answer that turns this guard into a miscompile.
  /// </summary>
  private static bool ContainsDataRead(IReadOnlyList<Syntax.Ast.Statement> body)
    => body.Any(statement => statement is Syntax.Ast.ReadStmt or Syntax.Ast.RestoreStmt
      || AstWalker.DescendantNodes(statement).Any(n => n is Syntax.Ast.ReadStmt or Syntax.Ast.RestoreStmt));

  /// <summary>
  /// The label a back-end-emitted CALL targets. A user procedure's label is the one the whole-program
  /// codegen bound for it; a runtime routine's is the named label the runtime marks, which is also
  /// what seeds the pb36 runtime trimmer - so a section only the routed function calls is kept.
  /// </summary>
  private Asm.Label? CalleeLabel(string name) {
    // A module-owned IR definition is not an assembly-runtime declaration, regardless of its prefix.
    if (this.GeneratedCalleeLabel(name) is { } generated)
      return generated;
    // ...but only when the runtime really has it. Asm.Lbl MINTS a label for any name, so a wrong or
    // stale RuntimeAbi row used to hand back a perfectly good Label that nothing would ever bind, and
    // the failure surfaced as "referenced but never bound" at LINK time - after every routing
    // decision, a long way from the row that caused it, and with the whole compilation to lose. The
    // probe emission the pb36 trimmer already keeps knows exactly which rt_ labels the runtime
    // defines, so the question is asked here, where the answer can still be a decline that costs one
    // function.
    // O0298: keep the legacy ABI for separately linked units and faithful builds. The optimized
    // standalone image can bind this same three-way comparison ABI to its word-wide implementation.
    if (name == "rt_strcmp" && this.Optimize && !this._allowExternalCalls)
      name = "rt_strcmpwide";
    if (name.StartsWith("rt_", System.StringComparison.Ordinal))
      return RuntimeTrimmer.Instance.ProviderOf.ContainsKey(name) ? this._asm.Lbl(name) : null;
    // A FAR ENTRY THUNK, which is a label this generator synthesizes rather than one any procedure
    // owns - see Ir.IrFarEntry. Asking for it here REGISTERS it, and EmitFarThunks runs after every
    // function is emitted, so every delegate and CODEPTR32 use the same adapter.
    if (name.StartsWith("thk_", System.StringComparison.Ordinal)) {
      var thunkTarget = name["thk_".Length..];
      var target = model.ProcedureList.FirstOrDefault(p =>
        Ir.IrLowering.IrNameOf(p).Equals(thunkTarget, System.StringComparison.OrdinalIgnoreCase) && !p.IsExternal);
      return target is null ? null : this.ThunkOf(target);
    }
    if (this.IsBackendSemanticMerge(name))
      return this._asm.Lbl(name);
    var proc = model.ProcedureList.FirstOrDefault(p =>
      Ir.IrLowering.IrNameOf(p).Equals(name, System.StringComparison.OrdinalIgnoreCase) && this.BackendProcs().ContainsKey(p));
    // ...or an EXTERNAL procedure, which has no body here to route and needs none: ProcLabelOf gives
    // it the link symbol its ALIAS names. Only when external calls are ENABLED, though. Without that,
    // ProcLabelOf hands back an ordinary
    // p_<name> that nothing will ever bind, and the assembler discovers it at the end - so the label
    // has to be refused here, where refusing costs one function instead of the whole compilation.
    if (proc is null && this._allowExternalCalls)
      proc = model.ProcedureList.FirstOrDefault(p =>
        Ir.IrLowering.IrNameOf(p).Equals(name, System.StringComparison.OrdinalIgnoreCase) && p.IsExternal);
    return proc is null ? null : this.ProcLabelOf(proc);
  }

  /// <summary>
  /// The first <c>rt_</c> routine <paramref name="machine"/> CALLs that the DOS runtime does not
  /// define, or null when every one of them exists.
  ///
  /// <para>
  /// Asked after SELECTION rather than of the IR, because the label a call carries is the selector's
  /// choice and not the IR's name: the bridge maps <c>rt_str_from_i16</c> onto the runtime's
  /// <c>rt_str_i16</c>, and the selector also names routines no IR declaration mentions at all
  /// (<c>rt_trunc</c>, <c>rt_lmul</c>, <c>rt_pow2</c>). Asking the machine code is what makes the
  /// question cover both without a second list to keep in step.
  /// </para>
  /// <para>
  /// It has to be asked HERE and not left to emission, which is what
  /// <see cref="ExternalCalleeDecline"/> already does for a user procedure - it skips <c>rt_</c> names
  /// entirely, so a stale bridge row reached hosted target machine emission, where nothing can decline any
  /// more.
  /// </para>
  /// </summary>
  private string? UndefinedRuntimeCallee(Backend.X86MachineFunction machine)
    => machine.AllInstructions
      .SelectMany(instruction => instruction.Operands)
      .OfType<Backend.MOperand.LabelRef>()
      .Select(label => label.Name)
      .Where(name => name.StartsWith("rt_", System.StringComparison.Ordinal))
      .Distinct(System.StringComparer.OrdinalIgnoreCase)
      .FirstOrDefault(name => this._backendModule?.FindFunction(name) is not { IsDeclaration: false }
        && !RuntimeTrimmer.Instance.ProviderOf.ContainsKey(name));

  /// <summary>
  /// Every routine <see cref="Backend.RuntimeAbi"/> claims the DOS runtime provides and it does not.
  ///
  /// <para>
  /// Empty is the invariant, and it is exposed rather than merely asserted because the alternative
  /// place to find out is a link error inside whichever program first calls the routine - long after
  /// the routing decision, and naming a symbol rather than the table row that invented it. A fixture
  /// reading this catches a stale row the moment it is written; <see cref="CalleeLabel"/> catches the
  /// same thing at compile time and turns it into one declined function.
  /// </para>
  /// </summary>
  public static IReadOnlyList<string> UnboundRuntimeCallees =>
    [.. Backend.RuntimeAbi.Labels.Where(name => !RuntimeTrimmer.Instance.ProviderOf.ContainsKey(name))];

  /// <summary>
  /// The cell a back-end-emitted access to a module variable resolves to: exactly the one the direct
  /// emitter uses for that symbol, so the two paths address the same storage. The IR names a global
  /// <c>g.&lt;name&gt;</c> and a STATIC local <c>static.&lt;procedure&gt;.&lt;name&gt;</c>.
  /// </summary>
  private Asm.Mem? DataCellOf(string name) => this.ResolveDataCell(name, materialize: true);

  /// <summary>
  /// Whether <see cref="DataCellOf"/> would find a cell for <paramref name="name"/> - the same
  /// decision, taken at ROUTING time, where the answer can still be a decline.
  ///
  /// It runs the resolver in probe mode rather than duplicating its conditions, because the two must
  /// never drift: the whole point is that what routing admits is exactly what emission can address.
  /// Probe mode is needed because resolving MATERIALIZES - it mints the IR data pool's label, interns
  /// a string literal, adds a float to the constant pool - and a function that resolves one reference
  /// and then declines on the next must leave none of that behind in the image.
  /// </summary>
  private bool DataCellResolves(string name) => this.ResolveDataCell(name, materialize: false) is not null;

  /// <summary>A stand-in for probe mode: only its NULLNESS is ever read there.</summary>
  private static readonly Asm.Mem _ProbeCell = Asm.Mem.Word(0);

  private VariableSymbol? ResolveModuleVariable(string sourceName) {
    if (model.ModuleVariables.TryGetValue(sourceName, out var exact))
      return exact;
    // The IR can use the unsuffixed spelling; only a unique match is addressable.
    var matches = model.ModuleVariables.Values
      .Where(symbol => symbol.Name.Equals(sourceName, System.StringComparison.OrdinalIgnoreCase))
      .Take(2)
      .ToList();
    return matches.Count == 1 ? matches[0] : null;
  }

  private IReadOnlyDictionary<string, int>? _independentWordCells;

  /// <summary>Ordinary scalar globals receive distinct data-area slots, emitted by symbol identity.
  /// Resolve both canonical and unsuffixed IR names exactly as emission does. Runtime variables and
  /// special storage do not share that layout guarantee.</summary>
  private IReadOnlyDictionary<string, int> IndependentWordCells() {
    if (this._independentWordCells is not null)
      return this._independentWordCells;
    var identities = new Dictionary<VariableSymbol, int>(ReferenceEqualityComparer.Instance);
    var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (var name in model.ModuleVariables.Keys.Concat(model.ModuleVariables.Values.Select(s => s.Name))) {
      if (this.ResolveModuleVariable(name) is not { Storage: VariableStorage.Global,
          Type: ScalarType { ByteSize: 2 }, ArrayClass: ArrayClass.Default } symbol
          || PowerBasic.Compiler.Runtime.DosRuntime.InternalVariableLabel(symbol.Name) is not null
          || model.ResourceData.ContainsKey(symbol))
        continue;
      if (!identities.TryGetValue(symbol, out var identity))
        identities.Add(symbol, identity = identities.Count);
      result["g." + name] = identity;
    }
    return this._independentWordCells = result;
  }

  private Asm.Mem? ResolveDataCell(string name, bool materialize) {
    if (this.ResolveImportedCell(name, materialize) is { } imported)
      return imported;
    if (name.StartsWith("g.", System.StringComparison.Ordinal))
      return this.ResolveModuleVariable(name[2..]) is { } symbol ? this.TryDirectCell(symbol) : null;
    if (name.StartsWith("static.", System.StringComparison.Ordinal)) {
      VariableSymbol? match = null;
      foreach (var procedure in model.ProcedureList)
        foreach (var symbol in procedure.Variables.Values)
          if (symbol.Storage == VariableStorage.Static
              && IrLowering.StaticGlobalName(procedure, symbol).Equals(name, System.StringComparison.Ordinal)) {
            if (match is not null && !ReferenceEquals(match, symbol))
              return null;
            match = symbol;
          }
      foreach (var symbol in model.ModuleVariables.Values)
        if (symbol.Storage == VariableStorage.Static
            && IrLowering.StaticGlobalName(null, symbol).Equals(name, System.StringComparison.Ordinal)) {
          if (match is not null && !ReferenceEquals(match, symbol))
            return null;
          match = symbol;
        }
      return match is null ? null : this.TryDirectCell(match);
    }
    // The IR's own DATA pool and read cursor. The direct emitter has its own pair - rt_datapool with
    // an ABSOLUTE rt_dataptr - and these are deliberately NOT those: the IR's cursor is a
    // blob-relative INDEX, so sharing the cell would make a routed READ and a directly-emitted
    // RESTORE disagree about what the number means. Two independent pairs are only safe because
    // nothing may use both, which BackendOwnsData enforces.
    if (name is ".data" or ".data_cursor" && !this.BackendOwnsData())
      return null;                                 // a procedure the direct emitter keeps reads DATA too
    if (name == ".data" && this._backendModule?.FindGlobal(".data") is { Bytes: { } dataBytes }) {
      if (!materialize)
        return _ProbeCell;
      this._irDataPool ??= this._asm.DefineLabel("ir_datapool");
      this._irDataBytes ??= dataBytes;
      return Asm.Mem.Word(this._irDataPool);
    }
    if (name == ".data_cursor") {
      if (!materialize)
        return _ProbeCell;
      this._irDataCursor ??= this._asm.DefineLabel("ir_dataptr");
      return Asm.Mem.Word(this._irDataCursor);
    }
    // A shared dynamic array's descriptor field. Like the DATA pool these are the IR's OWN cells and
    // not the direct emitter's packed descriptor, so the two must never both be live for one array -
    // SharedDynArrayUsersRouteTogether is what enforces that, and denying it here is what makes the
    // second routing pass leave the array to the direct emitter.
    if (name.StartsWith(".dyn.", System.StringComparison.Ordinal)) {
      if (!this.BackendOwnsSharedDynArrays())
        return null;
      if (!materialize)
        return _ProbeCell;
      if (!this._irDynCells.TryGetValue(name, out var label)) {
        label = this._asm.DefineLabel("ir_" + name[1..].Replace('.', '_'));
        this._irDynCells[name] = label;
      }
      return Asm.Mem.Word(label);
    }
    // The module dispatcher and interrupted procedures share zero-initialized registration state.
    if (this._backendModule?.FindGlobal(name) is { } eventCell
        && InstructionSelector.IsEventStateGlobal(eventCell)) {
      if (!materialize)
        return _ProbeCell;
      if (!this._irEventCells.TryGetValue(name, out var cell)) {
        cell = (this._asm.DefineLabel("ir_" + name[1..].Replace('.', '_')),
          checked(eventCell.Count * (eventCell.ValueType.Bits / 8)));
        this._irEventCells[name] = cell;
      }
      return Asm.Mem.Word(cell.Label);
    }
    // O0287's DS staging block. It is the routed path's own storage and carries no value between
    // the copy that fills it and the print that reads it, so one module-wide cell serves every
    // promotion - and its size is the one the pass asked for rather than a second constant here.
    if (name == ".o0287.printbuf") {
      if (this._backendModule?.FindGlobal(name) is not { Count: > 0 } staging)
        return null;
      if (!materialize)
        return _ProbeCell;
      this._irPrintBuf ??= this._asm.DefineLabel("ir_o0287_printbuf");
      this._irPrintBufBytes = System.Math.Max(this._irPrintBufBytes, staging.Count);
      return Asm.Mem.Word(this._irPrintBuf);
    }
    // Compiler-generated immutable lookup data has no corresponding source variable.
    if (name.StartsWith(".lut.", StringComparison.Ordinal)
        && this._backendModule?.FindGlobal(name) is { } lut
        && lut.HasLookupTableInitializer) {
      if (!materialize)
        return _ProbeCell;
      if (!this._irLookupTables.TryGetValue(name, out var table)) {
        table = (this._asm.DefineLabel($"ir_lut_{this._irLookupTables.Count}"),
          lut.GetLookupTableInitializerLittleEndian());
        this._irLookupTables.Add(name, table);
      }
      return Asm.Mem.Word(table.Label);
    }
    // code addresses and a frame's BP offsets (InstructionSelector.Unwind)
    if (name.StartsWith(MachineEmitter.FrameTablePrefix, StringComparison.Ordinal)) {
      if (!this._frameTables.TryGetValue(name, out var label))
        this._frameTables.Add(name, label = this._asm.DefineLabel($"ir_frame_{this._frameTables.Count}"));
      return Asm.Mem.Word(label);
    }
    // a string constant the IR interned (".str0"): its bytes go through this codegen's own literal
    // pool, so the routed PRINT and a directly-emitted one share the identical pooled bytes
    if (name.StartsWith(".str", System.StringComparison.Ordinal)
        && this._backendModule?.FindGlobal(name) is { Bytes: { } bytes })
      return materialize
        ? Asm.Mem.Word(this.LiteralOf(System.Text.Encoding.Latin1.GetString(bytes)))
        : _ProbeCell;
    // Exact x87 constants get ten-byte cells; narrowing them through the qword pool loses MBF64 bits.
    if (name.StartsWith(".fc80.", System.StringComparison.Ordinal)
        && name.Length == 26
        && ushort.TryParse(name.AsSpan(6, 4), System.Globalization.NumberStyles.HexNumber,
             System.Globalization.CultureInfo.InvariantCulture, out var signExponent)
        && ulong.TryParse(name.AsSpan(10, 16), System.Globalization.NumberStyles.HexNumber,
             System.Globalization.CultureInfo.InvariantCulture, out var significand))
      return materialize
        ? Asm.Mem.Tbyte(this.Float80ConstOf(new IrFloat80(signExponent, significand)))
        : _ProbeCell;
    // Binary64-exact float literals keep the existing qword pool and its byte-identical output.
    if (name.StartsWith(".fc.", System.StringComparison.Ordinal)
        && long.TryParse(name[4..], System.Globalization.NumberStyles.HexNumber,
             System.Globalization.CultureInfo.InvariantCulture, out var bits))
      return materialize
        ? Asm.Mem.Qword(this.FloatConstOf(System.BitConverter.Int64BitsToDouble(bits)))
        : _ProbeCell;
    // a runtime data cell (rt_curout, rt_col, rt_colptr): the runtime binds these named labels, and
    // the back end addresses the very same ones the direct emitter does
    if (name.StartsWith("rt_", System.StringComparison.Ordinal))
      return Asm.Mem.Word(this._asm.Lbl(name));
    return null;   // any other synthesized IR global is not addressable here yet
  }

  /// <summary>
  /// Whether EVERY global <paramref name="fn"/> names has a cell the emitter can address. Asked at
  /// ROUTING time and not at emission, because by emission the only answer left is an exception -
  /// <see cref="DataCellOf"/> handing back null there means "the routing admitted a reference it
  /// cannot address", and a decline is what that should have been.
  ///
  /// <para>
  /// It used to ask only about the DATA pool, and the rest of the resolver's refusals reached emission
  /// and ended the compilation. The one a program can actually provoke is the ambiguous global: the IR
  /// names a module variable by its source spelling WITHOUT the type suffix, and the binder's table is
  /// keyed WITH it, so <c>DIM total%</c> beside <c>DIM total&amp;</c> gives two symbols for one
  /// <c>g.total</c>. Resolving that to either would alias two variables onto one cell, so the resolver
  /// is right to refuse - it simply had nowhere to say so. A rank-2 <c>SHARED</c> pair like that, read
  /// and written from a SUB, raised "no data cell for global 'g.total'" out of
  /// the target machine data resolver in both optimizer modes.
  /// </para>
  /// </summary>
  private bool DataGlobalsResolve(IrFunction fn, out string? unaddressable) {
    unaddressable = fn.Blocks.SelectMany(b => b.Instructions)
      .SelectMany(i => i.Operands)
      .OfType<IrGlobalVariable>()
      .Select(g => g.Name)
      .Distinct(System.StringComparer.Ordinal)
      .FirstOrDefault(name => !this.DataCellResolves(name));
    return unaddressable is null;
  }

  /// <summary>
  /// Why an EXTERNAL procedure called by <paramref name="fn"/> cannot cross the routed ABI or resolve
  /// to a linker-visible label, or null when every declaration is callable.
  ///
  /// The selector routes such a call the way it routes a defined one, because an imported procedure
  /// has a source-declared signature and convention - but only the code generator knows whether link
  /// inputs are enabled and whether that ABI is selectable. A declaration that has neither a compatible
  /// call shape nor a linker-visible label declines here, before emission can fail or miscompile it.
  /// </summary>
  private string? ExternalCalleeDecline(IrFunction fn) {
    foreach (var callee in fn.Blocks.SelectMany(b => b.Instructions)
        .OfType<IrCall>()
        .Select(c => c.Callee)
        .OfType<IrFunction>()
        .Where(f => f.IsDeclaration
                    && !f.Name.StartsWith("rt_", System.StringComparison.Ordinal)
                    && !f.Name.StartsWith("llvm.", System.StringComparison.Ordinal))) {
      var external = model.ProcedureList.FirstOrDefault(p => p.IsExternal
        && p.Name.Equals(callee.Name, System.StringComparison.OrdinalIgnoreCase));
      if (external is not null && !this._allowExternalCalls)
        return $"routing: external procedure {external.Name} (no $LINK provides it)";
      if (external is not null && BackendCallAbiReason(external) is { } abiReason)
        return $"routing: external callee '{callee.Name}' {abiReason["filter: ".Length..]}";
      if (this.CalleeLabel(callee.Name) is null)
        return "routing: a callee has no link symbol - it is EXTERNAL, or its own body did not lower";
    }
    return null;
  }

  /// <summary>The names of the defined functions <paramref name="fn"/> calls directly (its ABI partners).</summary>
  private static IEnumerable<string> CalleeNames(IrFunction fn) {
    foreach (var instruction in fn.Blocks.SelectMany(b => b.Instructions)) {
      if (instruction is IrCall { Callee: IrFunction { IsDeclaration: false } called })
        yield return called.Name;   // a runtime routine has a fixed ABI of its own - it is not converted
      // A delegate names its target without calling it, and the reference is the whole point: the
      // procedure a closure carries is reached only through its far entry thunk, so a liveness walk
      // that looked at calls alone concluded a lambda nothing calls directly is dead and dropped the
      // body the delegate was about to jump into.
      foreach (var operand in instruction.Operands)
        if (operand is IrFarEntry { Target.IsDeclaration: false } farEntry)
          yield return farEntry.Target.Name;
    }
  }

  /// <summary>
  /// The procedures the x86-16 back end compiled, by name. This is what a test asks instead of
  /// inferring routing from "the image changed" - the honest question is whether the back end took
  /// the function, and the answer must not depend on its output happening to differ.
  /// </summary>
  public IEnumerable<string> BackendRoutedNames =>
    this.BackendProcs().Keys.Select(p => p.Name).Concat(this.BackendMain() is null ? [] : ["main"]);

  /// <summary>
  /// The procedures the pipeline removed as unreachable - inlined into every caller, or reached only
  /// from code that is itself gone. They are neither routed nor declined: nothing compiles them because
  /// nothing needs them, which is what a coverage count has to be told.
  /// </summary>
  public IEnumerable<string> BackendEliminatedNames {
    get {
      _ = this.BackendProcs();
      return this._eliminatedProcedures.OfType<Semantics.ProcedureSymbol>().Select(p => p.Name);
    }
  }

  private HashSet<string> PlanShutdownFunctions() {
    if (this._backendModule is not { OwnsProcedureAbi: true } module || this._backendMain is null)
      return [];
    var products = new List<IrMachineFunction> { this._backendMain };
    products.AddRange(this.BackendProcs().Values.Select(item => item.Machine));
    if (this._backendGenerated is { } generated)
      products.AddRange(generated.Values.Select(item => item.MachineProduct));
    if (this._backendSemanticMerges is { } helpers)
      products.AddRange(helpers.Values.Select(item => item.MachineProduct));
    if (products.Any(product => product.Source.HasInlineAsm || product.Source.HasErrorHandler
          || product.Source.AddressTakenBlocks().Count != 0))
      return [];

    var graph = IrCallGraph.Build(module);
    if (products.Any(product => graph.HasIndirectCallsFrom(product.Source)))
      return [];
    var visible = products.Where(product => graph.IsFullyVisible(product.Source))
      .Select(product => product.Function.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    return ShutdownCodeIsolation.PlanFunctions(products.Select(product => product.Function).ToArray(), visible);
  }

  private bool TryDeferShutdownFunction(string name, Action emit) {
    if (this._shutdownFragments is not { } fragments || this._shutdownFunctions?.Contains(name) != true)
      return false;
    fragments.Add(emit);
    return true;
  }

  /// <summary>Places routed source definitions into O0385 chains only in a final standalone image.</summary>
  private void EmitBackendProcedures(bool standalone) {
    var backend = this.BackendProcs();
    // O0397 first clusters callback targets; O0385 then chains already-proved tail transfers.
    var procedures = this.OrderIndirectTargets(model.ProcedureList
      .Where(proc => !proc.IsExternal && backend.ContainsKey(proc))).ToArray();
    // O0388 shortens every selected tail transfer; O0385 below may then chain terminal ones.
    procedures = [.. TailCallLayout.Order(procedures, proc => backend[proc].Machine.Function, this.CanPlaceTailCalls())];
    // Opaque assembly anywhere in the module may depend on the original physical procedure order.
    var optimize = standalone && this._backendModule?.Functions.Any(function => function.HasInlineAsm) == false;
    if (this.HasCodeSegments) {
      // the main segment's procedures first, then each far segment's in source order; far procedures
      // never tail-transfer, so no fall-through chain exists to keep
      foreach (var proc in procedures.OrderBy(proc => proc.CodeSegment))
        this.EmitBackendFunction(proc);
      return;
    }
    if (!optimize) {
      foreach (var proc in procedures)
        this.EmitBackendFunction(proc);
      return;
    }

    var byMachine = procedures.ToDictionary(proc => backend[proc].Machine);
    var plan = CrossFunctionFallthrough.Plan(procedures.Select(proc => backend[proc].Machine).ToArray(), true);
    foreach (var (function, isFallThroughTarget) in plan)
      this.EmitBackendFunction(byMachine[function], isFallThroughTarget);
  }

  /// <summary>Emits a back-end-compiled function, eliding its BP frame only when O0070's IR and final-machine proofs both hold.</summary>
  private void EmitBackendFunction(ProcedureSymbol proc, bool isFallThroughTarget = false) {
    var (machine, elideFrame) = this.BackendProcs()[proc];
    var segment = proc.CodeSegment;
    if (segment == 0 && this.TryDeferShutdownFunction(machine.Function.Name, () => this.EmitBackendFunction(proc)))
      return;
    this.InCodeSegment(segment, () => this.EmitBackendFunctionBody(proc, machine, elideFrame, isFallThroughTarget));
    this._backendEmittedNames.Add(proc.Name);
    this.EmitBackendSemanticMerges();
    this.EmitBackendGeneratedFunctions();
  }

  private void EmitBackendFunctionBody(ProcedureSymbol proc, IrMachineFunction machine, bool elideFrame,
      bool isFallThroughTarget) {
    var asm = this._asm;
    var segment = proc.CodeSegment;
    var paramBytes = this.LayoutFrame(proc);       // assigns each parameter its [BP+offset]
    // Padding would separate an O0385 fall-through target from its predecessor's tail.
    if (!isFallThroughTarget)
      this.AlignBackendFunction(IrLowering.IrNameOf(proc));
    if (segment == 0)
      this.EmitLayoutEntryPadding(IrLowering.IrNameOf(proc));
    var entryLabel = this.ProcLabelOf(proc);
    asm.MarkLabel(entryLabel);
    var paramOffsets = proc.Parameters.Select(p => p.Offset).ToArray();
    IReadOnlyList<Asm.Reg>? irLayoutSpills = null;   // set where the layout comes from the IR signature
    // ...but a source parameter is not always ONE IR argument. A pb36 delegate is four, because eight
    // bytes of closure are not a shape the IR's type lattice has, so an array with one entry per
    // source parameter is both too short to index and wrong where it does. Where the counts differ,
    // the incoming layout comes from the IR signature through the same X86CallAbi derivation a
    // rewritten signature uses - which is also what makes RET n pop the right number of bytes.
    // Wide BYVAL parameters similarly arrive as pointers, not inline copies of their source types.
    if (this._backendModule?.FindFunction(Ir.IrLowering.IrNameOf(proc)) is { } routedSignature
        && (routedSignature.Parameters.Count != proc.Parameters.Count
          || proc.Parameters.Any(p => p.Type is WideIntType)
          || ConventionRegisters(this.EffectiveConvention(proc)).Length > 0)
        && X86CallAbi.TryDefinitionStackLayout(routedSignature, out var widened, out _)) {
      paramOffsets = widened.ParameterOffsets;
      paramBytes = widened.ParameterBytes;
      irLayoutSpills = widened.Spills;
    }
    // Source procedures still get their public/export frame from ProcedureSymbol. Generated private
    // definitions use the equivalent IR-derived layout in CodeGenerator.BackendGenerated.cs.
    //
    // ...and so does a source procedure whose signature an interprocedural pass REWROTE. Its
    // declaration is no longer what the call sites push, so it takes the same IR-derived layout,
    // from the same X86CallAbi.TryDefinitionStackLayout. LayoutFrame still runs above: it places the
    // LOCALS and raises the register-parameter diagnostic, neither of which moves.
    if (this._backendRewrittenFrames?.TryGetValue(proc, out var rewritten) == true) {
      paramOffsets = rewritten.ParameterOffsets;
      paramBytes = rewritten.ParameterBytes;
      irLayoutSpills = rewritten.Spills;
    }
    var convention = this.EffectiveConvention(proc);
    var calleeCleanupBytes = CallerCleansStack(convention) ? 0 : paramBytes;
    // paramBytes counts only stack parameters. FASTCALL consumes those in RET n; WATCALL leaves them
    // for its caller. Register spills are frame storage discarded by MOV SP,BP in either convention.
    // The registers its prologue spills come from the same IR layout as its parameter offsets.
    var spillRegs = irLayoutSpills?.ToArray() ?? RegisterSpillOrder(proc, convention);
    // a far segment keeps nothing of its procedures in the main segment: no shutdown fragment, no
    // literal pool, no sampling probe
    var near = segment == 0;
    X86ProductionEmitter.EmitFunction(asm, machine, this.FarParameterOffsets(paramOffsets), calleeCleanupBytes,
      this.CalleeLabel, this.DataCellOf,
      alignLoops: this.Optimize && this.Cost.AlignHotLoops, allowFrameElision: elideFrame, registerSpills: spillRegs,
      emitInlineAsm: this.EmitRoutedInlineAsm,
      observeBlock: near ? this.SampleObserver(this._backendModule?.FindFunction(IrLowering.IrNameOf(proc))) : null,
      procedureEntry: this.ProcLabelOf(proc),
      deferShutdown: near ? this.ShutdownFragmentSink : null, afterBlock: near ? this.HotLiteralPoolsAfter(machine) : null,
      far: this.FarCallsFor(segment, procedure: true));
    if (near)
      this.EndLayoutCaller(IrLowering.IrNameOf(proc), entryLabel);
    var tracked = this._allowExternalCalls || this._isUnit;
    if (tracked || this.MeasureProcedures) {
      // The final machine block can contain its own anonymous table labels. Record the actual end,
      // before emitting any generated helpers, rather than treating those data labels as boundaries.
      var end = asm.DefineLabel();
      asm.MarkLabel(end);
      if (tracked)
        this.TrackPostLinkFunction(proc, machine.Function, this.ProcLabelOf(proc), end);
      if (this.MeasureProcedures)
        this._procedureEnds[proc] = end;
    }
  }
}
