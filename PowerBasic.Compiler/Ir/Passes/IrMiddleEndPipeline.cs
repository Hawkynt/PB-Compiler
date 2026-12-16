using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// The sole owner of production IR middle-end policy. <see cref="IrPassManager"/> is the execution
/// engine; this type decides which transformations form the legalization and optimizing pipelines.
/// Keeping policy here prevents the old monolithic pass-manager API from becoming a second middle end.
/// </summary>
public static class IrMiddleEndPipeline {

  /// <summary>Builds the representation-only pipeline required even when source optimization is disabled.</summary>
  public static IrPassManager Legalize(bool recoverIntegerArithmetic = false) => new IrPassManager()
    .InFunctionPhase(IrMiddleEndPhase.Legalization)
    .AddAnalyzedWhen(recoverIntegerArithmetic, "integer-recovery", IntegerRecovery.Run)
    .AddAnalyzed("mem2reg-faithful", Mem2Reg.RunForFaithfulSelection)
    .AddAnalyzed("instcombine-faithful", (fn, _) => Conservative(() => InstCombine.RunForFaithfulSelection(fn)))
    .AddAnalyzed("dce", Dce.Run)
    .AddAnalyzed("simplifycfg", (fn, _) => Conservative(() => SimplifyCfg.Run(fn, allowDuplication: false)));

  /// <summary>Builds the analysis-aware optimizing middle end in its proven relative order.</summary>
  public static IrPassManager Standard(bool optimizeForSpeed = false, bool includeModulePasses = true,
      IrDataLayoutTarget? dataLayoutTarget = null, bool enableFpLookupTables = false, bool optimizeForSize = false,
      IIrArithmeticCostModel? arithmeticCostModel = null,
      int minimumIntegerStorageBits = 16,
      bool recoverIntegerArithmetic = false,
      IIrCallCostModel? callCostModel = null,
      bool narrowProvenWords = false, bool allowPhiThreadDuplication = true,
      IIrLoopCostModel? loopCostModel = null,
      int loopVectorBytes = 0, bool deferPackedRuntime = false,
      int packedVectorBytes = 0, bool preserveSourceGlobalLayout = false,
      bool roundedIeeeLookupTables = false, bool nativeX87LookupTables = false,
      TargetCost? staticSearchCost = null, bool enableFpReductionSplitting = false,
      int traceDuplicationBudget = 4, TargetCost? targetCost = null)
    => new IrPassManager { OptimizeForSpeed = optimizeForSpeed }
    .InEarlyModulePhase(IrMiddleEndPhase.Canonicalization)
    .AddEarlyModuleConservativeWhen(includeModulePasses, "array-zero-fill", ArrayZeroFillElision.Run)
    .InFunctionPhase(IrMiddleEndPhase.SsaPreparation)
    .AddAnalyzedWhen(recoverIntegerArithmetic, "integer-recovery", IntegerRecovery.Run)
    .AddAnalyzed("storagenarrow", (fn, analyses) => StorageNarrowing.Run(fn, minimumIntegerStorageBits, analyses))
    .AddAnalyzed("mem2reg", Mem2Reg.Run)
    .AddAnalyzed("storagenarrow-ssa", (fn, analyses) => StorageNarrowing.Run(fn, minimumIntegerStorageBits, analyses))
    .InFunctionPhase(IrMiddleEndPhase.DataLayout)
    .AddAnalyzed("structpack", (fn, _) => Conservative(() => StructurePackingByRange.Run(fn)))
    .AddAnalyzed("fieldreorder", (fn, _) => Conservative(() => FieldReordering.Run(fn)))
    .AddAnalyzed("hotcold", (fn, _) => Conservative(() => HotColdFieldSplitting.Run(fn)))
    .AddAnalyzed("aos2soa", (fn, _) => Conservative(() => ArrayOfStructsToStructOfArrays.Run(fn)))
    .AddAnalyzed("transpose", (fn, _) => Conservative(() => DataTransposition.Run(fn)))
    .AddAnalyzed("arrayfusion", (fn, _) => Conservative(() => TemporaryArrayFusion.Run(fn)))
    .AddAnalyzed("arraycontract", (fn, _) => Conservative(() => ArrayContraction.Run(fn)))
    .AddAnalyzed("prefixscan", (fn, _) => Conservative(() => ParallelPrefixScan.Run(fn)))
    .AddAnalyzedWhen(dataLayoutTarget?.PointerBits > 16, "ptrcompress",
      (fn, _) => Conservative(() => PointerCompression.Run(fn, dataLayoutTarget!.PointerBits)))
    .AddAnalyzedWhen(dataLayoutTarget?.CacheSizeBytes > 0, "cachepad",
      (fn, _) => Conservative(() => CacheConflictPadding.Run(fn, dataLayoutTarget!.CacheSizeBytes,
        dataLayoutTarget.CacheLineBytes, dataLayoutTarget.CacheAssociativity)))
    .AddAnalyzedWhen(dataLayoutTarget?.VectorBytes > 1, "arraypad",
      (fn, _) => Conservative(() => ArrayPaddingAlignment.Run(fn, dataLayoutTarget!.VectorBytes)))
    .AddAnalyzedWhen(dataLayoutTarget?.VectorBytes > 1, "arrayalign",
      (fn, _) => Conservative(() => ArrayBaseAlignment.Run(fn, dataLayoutTarget!.VectorBytes, dataLayoutTarget.PointerBits)))
    .InFunctionPhase(IrMiddleEndPhase.LoopPreparation)
    .AddAnalyzed("looptemp-reuse", (fn, _) => Conservative(() => LoopTemporaryReuse.Run(fn)))
    .AddAnalyzed("overflow-version", (fn, _) => Conservative(() => SpeculativeOverflowElimination.Run(fn)))
    .AddAnalyzed("ownershipbatch", (fn, _) => Conservative(() => OwnershipBatching.Run(fn)))
    .AddAnalyzed("unroll-and-jam", (fn, _) => Conservative(() => LoopUnrollAndJam.Run(fn)))
    .AddAnalyzedWhen(optimizeForSpeed && packedVectorBytes > 0, "pgo-packed",
      (fn, _) => Conservative(() => PackedLoopVectorization.RunProfiled(fn, packedVectorBytes)))
    .AddAnalyzed("unroll", (fn, _) => Conservative(() => LoopUnroll.Run(fn, runtimeUnrolling: optimizeForSpeed,
      deferPackedRuntime: deferPackedRuntime,
      fpReductionFlags: optimizeForSpeed && enableFpReductionSplitting ? IrFastMathFlags.Fast : IrFastMathFlags.None)))
    .InFunctionPhase(IrMiddleEndPhase.ScalarSimplification)
    .AddAnalyzed("instcombine", (fn, _) => Conservative(() => InstCombine.Run(fn)))
    .AddAnalyzed("knownbits", KnownBitsSimplify.Run)
    .AddAnalyzedWhen(optimizeForSpeed, "demandedbits",
      (fn, analyses) => DemandedBits.Run(fn, analyses, minimumIntegerStorageBits, arithmeticCostModel))
    .AddAnalyzed("sccp", (fn, _) => Conservative(() => Sccp.Run(fn)))
    .AddAnalyzed("correlate", CorrelatedValueProp.Run)
    .AddAnalyzed("bbversion", (fn, analyses) => BasicBlockVersioning.Run(fn, analyses,
      optimizeForSize, dataLayoutTarget?.VectorBytes ?? 1, (callCostModel as TargetCost)?.BranchMispredictPenalty ?? 0,
      narrowProvenWords, minimumIntegerStorageBits))
    .AddAnalyzed("ptrcheck", PointerCheckElim.Run)
    .AddAnalyzed("rangefold", RangeCheckElim.Run)
    .AddAnalyzedWhen(narrowProvenWords, "narrow-proven",
      (fn, analyses) => Conservative(() => ProvenIntegerNarrowing.Run(fn, analyses.Get(Analysis.IrAnalyses.Ranges))))
    .AddAnalyzedWhen(optimizeForSpeed, "specnarrow", (fn, _) => Conservative(() => SpeculativeIntegerNarrowing.Run(fn)))
    .AddAnalyzed("conversion-rangefold", ConversionRangeCheckElim.Run)
    .AddAnalyzed("overflow-coalesce", (fn, _) => Conservative(() => OverflowCheckCoalescing.Run(fn)))
    .AddAnalyzed("sroa", (fn, _) => Conservative(() => ScalarReplaceArrays.Run(fn)))
    .AddAnalyzed("aggregate-sroa", (fn, _) => Conservative(() => ScalarReplaceAggregates.Run(fn)))
    .InFunctionPhase(IrMiddleEndPhase.MemoryAndObjects)
    .AddAnalyzed("storagenarrow2", (fn, analyses) => StorageNarrowing.Run(fn, minimumIntegerStorageBits, analyses))
    .AddAnalyzed("mem2reg2", Mem2Reg.Run)
    .AddAnalyzed("storagenarrow-ssa2", (fn, analyses) => StorageNarrowing.Run(fn, minimumIntegerStorageBits, analyses))
    .AddAnalyzed("strcow", (fn, _) => Conservative(() => StringCopyOnWriteElision.Run(fn)))
    .AddAnalyzed("ownership-elision", (fn, _) => Conservative(() => HandleOwnershipElision.Run(fn)))
    .InFunctionPhase(IrMiddleEndPhase.ArithmeticSimplification)
    .AddAnalyzed("fpsimplify", (fn, analyses) => FpSimplify.Run(fn,
      optimizeForSpeed ? IrFastMathFlags.Fast : IrFastMathFlags.None, analyses))
    .AddAnalyzed("reassociate", Reassociate.Run)
    .AddAnalyzedWhen(optimizeForSpeed, "fpfast",
      (fn, _) => Conservative(() => FpFastMath.Run(fn, IrFastMathFlags.Fast)))
    .AddAnalyzed("eqsat", (fn, _) => Conservative(() => EqualitySaturation.Run(fn)))
    .AddAnalyzed("division-special-cases", DivisionSpecialCases.Run)
    .AddAnalyzed("verified-arith", (fn, _) => Conservative(() => VerifiedArithmeticLowering.Run(fn, optimizeForSpeed)))
    .AddAnalyzed("polynomial", (fn, _) => Conservative(() => PolynomialEvaluation.Run(fn)))
    .AddAnalyzedWhen(optimizeForSpeed, "fixed-point-for", (fn, _) => Conservative(() => FixedPointForCounters.Run(fn)))
    .AddAnalyzed("silent-fixed-point", SilentFixedPoint.Run)
    .AddAnalyzed("demote", (fn, _) => Conservative(() => FloatDemotion.Run(fn)))
    .AddAnalyzed("loopfusion", (fn, _) => Conservative(() => LoopFusion.Run(fn)))
    // Cache blocking needs the original affine subscripts, before IV simplification carries them in phis.
    .AddAnalyzedWhen(optimizeForSpeed && !optimizeForSize && targetCost?.LoopTileSize(1) > 0, "tiling",
      (fn, _) => Conservative(() => LoopTiling.Run(fn, targetCost!)))
    .AddAnalyzed("ivsimplify", InductionVariableSimplification.Run)
    .AddAnalyzed("phicong", (fn, _) => Conservative(() => PhiCongruence.Run(fn)))
    .AddAnalyzedWhen(optimizeForSpeed && !optimizeForSize && traceDuplicationBudget > 0, "trace",
      (fn, _) => Conservative(() => TraceFormation.Run(fn, traceDuplicationBudget)))
    .AddAnalyzed("gvn", Gvn.Run)
    .InFunctionPhase(IrMiddleEndPhase.MemoryOptimization)
    .AddAnalyzed("memopt", (fn, analyses) => RedundantMemory.Run(fn, analyses,
      dataLayoutTarget?.LinearPointerAddresses == true))
    .AddAnalyzed("dse", DeadStoreElim.Run)
    .InFunctionPhase(IrMiddleEndPhase.LoopOptimization)
    .AddAnalyzed("interchange", (fn, analyses) =>
      LoopInterchange.RunAnalyzed(fn, analyses, loopCostModel, Math.Max(loopVectorBytes, dataLayoutTarget?.VectorBytes ?? 0)))
    .AddAnalyzed("skew", (fn, _) => Conservative(() => LoopSkewing.Run(fn)))
    .AddAnalyzedWhen(optimizeForSpeed && !optimizeForSize, "distribution", (fn, _) => Conservative(() => LoopDistribution.Run(fn)))
    .AddAnalyzed("licm", Licm.Run)
    .AddAnalyzed("bounds-motion", BoundsCheckMotion.Run)
    .AddAnalyzed("loop-dse", LoopDeadStoreElimination.Run)
    .AddAnalyzed("reciprocal-reuse", (fn, analyses) => ReciprocalSequenceReuse.Run(fn, arithmeticCostModel, analyses))
    .AddAnalyzed("unswitch", (fn, _) => Conservative(() => LoopUnswitch.Run(fn)))
    .AddAnalyzed("loopversion", (fn, analyses) => {
      var versioned = LoopVersioning.Run(fn, analyses);
      if (versioned.Changes == 0)
        return versioned;
      // Refresh the shared cache before consuming the new CFG's alias facts.
      analyses.Invalidate(versioned.PreservedAnalyses);
      var forwarded = RedundantMemory.Run(fn, analyses);
      return IrPassResult.Changed(versioned.Changes + forwarded.Changes);
    })
    // Do not feed the newly constant residual branch back into the unswitcher in this sweep.
    .AddAnalyzed("loop-peel", LoopPeeling.Run)
    .AddAnalyzed("dce", Dce.Run)
    .AddAnalyzed("allocsink", (fn, _) => Conservative(() => AllocationSinking.Run(fn)))
    .AddAnalyzed("closed-form", (fn, _) => Conservative(() => RecurrenceClosedForm.Run(fn, includeGeometric: optimizeForSpeed)))
    .AddAnalyzedWhen(optimizeForSpeed, "deadloop", (fn, _) => Conservative(() => DeadLoopElimination.Run(fn)))
    .InFunctionPhase(IrMiddleEndPhase.LateScalarCleanup)
    .AddAnalyzed("ifconv", (fn, _) => Conservative(() =>
      (optimizeForSpeed ? IfConversion.RunExtremaScans(fn) : 0) + IfConversion.Run(fn)))
    .AddAnalyzed("simplifycfg", (fn, _) => Conservative(() => SimplifyCfg.Run(fn, allowPhiThreadDuplication && !optimizeForSize)))
    .AddAnalyzed("tailrec", (fn, _) => Conservative(() => TailRecursion.Run(fn)))
    .AddAnalyzed("console-setters", ConsoleSetterCoalescing.Run)
    .AddAnalyzed("switchform", (fn, _) => Conservative(() => SwitchFormation.Run(fn)))
    .InModulePhase(IrMiddleEndPhase.Interprocedural)
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSpeed, "cold-outline", ColdCodeOutlining.Run)
    .AddModuleAnalyzedWhen(includeModulePasses, "icp",
      (module, analyses) => IndirectCallPromotion.Run(module, analyses, callCostModel))
    .AddModuleAnalyzedWhen(includeModulePasses, "return-structure-reduction", ReturnStructureReduction.Run)
    .AddModuleAnalyzedWhen(includeModulePasses, "argstruct", ArgumentStructureReduction.Run)
    .AddModuleAnalyzedWhen(includeModulePasses && optimizeForSpeed, "spec-devirt", SpeculativeDevirtualization.Run)
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSpeed, "inline-speed",
      module => Inliner.Run(module, optimizeForSpeed: true))
    .AddModuleAnalyzedWhen(includeModulePasses && optimizeForSpeed, "ctxclone", ContextSensitiveCloning.Run)
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSpeed, "inline-context",
      module => Inliner.Run(module, optimizeForSpeed: true))
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSpeed, "libcalls", LibraryCallRecognition.Run)
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSpeed, "bubble-sort", BubbleSortRecognition.Run)
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSpeed, "static-search",
      module => StaticSearchRecognition.Run(module,
        staticSearchCost ?? arithmeticCostModel as TargetCost ?? callCostModel as TargetCost))
    .AddModuleConservativeWhen(includeModulePasses, "bitsets", module => BitsetSubstitution.Run(module, preserveSourceGlobalLayout))
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSpeed, "lutgen",
      module => LookupTableGeneration.Run(module, callCostModel, enableFpLookupTables, roundedIeeeLookupTables, nativeX87LookupTables))
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSpeed, "fpdomain",
      module => FpDomainSpecialization.Run(module, enableFpLookupTables))
    .AddModuleConservativeWhen(includeModulePasses, "lutelim", LookupTableElimination.Run)
    .AddModuleConservativeWhen(includeModulePasses, "const-data-merge", ConstantDataMerging.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strfold", StringConstantFold.Run)
    .AddModuleConservativeWhen(includeModulePasses, "draw-string-specialization", DrawStringSpecialization.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strchain", StringConcatChain.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strappend", StringAppendInPlace.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strcapacity",
      module => StringCapacityHoisting.Run(module, includeCharacterFill: optimizeForSpeed))
    .AddModuleConservativeWhen(includeModulePasses, "strcmpeq", StringCompareEquality.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strempty", StringEmptinessTest.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strslice", StringSliceLength.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strbyte", StringByteRead.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strview", StringSliceView.Run)
    .AddModuleConservativeWhen(includeModulePasses, "strcoalesce", StringAllocationCoalescing.Run)
    .AddModuleConservativeWhen(includeModulePasses, "readonly-globals", ReadOnlyGlobals.Run)
    .AddModuleConservativeWhen(includeModulePasses, "localize-globals", LocalizeGlobals.Run)
    .AddModuleConservativeWhen(includeModulePasses, "global-storage-narrow",
      module => StorageNarrowing.RunGlobals(module, minimumIntegerStorageBits))
    .AddModuleAnalyzedWhen(includeModulePasses, "devirt", WholeProgramDevirtualization.Run)
    .AddModuleAnalyzedWhen(includeModulePasses, "ipconstprop", IpConstantProp.Run)
    .AddModuleConservativeWhen(includeModulePasses, "pure-calls", PureCallEvaluation.Run)
    .AddModuleAnalyzedWhen(includeModulePasses, "dead-pure-calls", FunctionSummaries.RemoveDeadPureCalls)
    .AddModuleConservativeWhen(includeModulePasses && optimizeForSize, "semantic-merge", SemanticFunctionMerging.Run);

  /// <summary>
  /// Runs the production native middle end with the historical sweep/restart order intact. Policy,
  /// including the final ordinary inliner, lives here so backend routing cannot grow a second optimizer.
  /// </summary>
  public static void RunNativeModule(
      IrModule module,
      bool optimize,
      bool optimizeForSpeed = false,
      bool optimizeForSize = false,
      IIrArithmeticCostModel? arithmeticCostModel = null,
      int minimumIntegerStorageBits = 16,
      bool recoverIntegerArithmetic = false,
      TargetCost? targetCost = null,
      IIrCallCostModel? callCostModel = null,
      int packedVectorBytes = 0,
      bool packVideoStores = true, bool nativeX87LookupTables = false,
      bool legalizeQwords = false) {
    ArgumentNullException.ThrowIfNull(module);

    // The target-neutral IR can carry operations wider than the scalar machine. The DOS target
    // may use its packed kernels; otherwise legalize them before any scalar-only analysis.
    if (!IrExtendedLegalization.TryRun(module, out _, packedVectorBytes)) {
      CompleteSsaBoundary(module);
      return;
    }

    if (legalizeQwords)
      IrExtendedLegalization.RunQwordFallbacks(module);

    // A complete block of compiler-owned MOV-immediate stores contains no
    // hidden flag or register dependencies. Promote it before SSA formation
    // so the existing DSE/SCCP/const-propagation passes can consume it.
    // Mixed or unrecognized inline ASM stays opaque for the whole function.
    if (optimize)
      InlineAsmPureStorePromotion.Run(module);

    Func<IrPassManager> pipeline = optimize
      ? () => Standard(optimizeForSpeed,
          arithmeticCostModel: arithmeticCostModel ?? targetCost,
          callCostModel: callCostModel ?? targetCost,
          allowPhiThreadDuplication: !optimizeForSize,
          targetCost: optimizeForSize ? null : targetCost,
          minimumIntegerStorageBits: minimumIntegerStorageBits,
          recoverIntegerArithmetic: recoverIntegerArithmetic,
          narrowProvenWords: minimumIntegerStorageBits <= 16,
          loopCostModel: targetCost,
          loopVectorBytes: packedVectorBytes,
          deferPackedRuntime: optimizeForSpeed && packedVectorBytes >= 8,
          packedVectorBytes: packedVectorBytes,
          preserveSourceGlobalLayout: true,
          nativeX87LookupTables: nativeX87LookupTables,
          staticSearchCost: targetCost,
          traceDuplicationBudget: optimizeForSize ? 0 : (targetCost ??
            new TargetCost(CpuTier.I8086, optimizeForSpeed ? CostObjective.Speed : CostObjective.Balanced))
            .MaxTraceDuplicationInstructions)
      : () => Legalize(recoverIntegerArithmetic);

    pipeline().RunOnModule(module);
    new IrPassManager().InEarlyModulePhase(IrMiddleEndPhase.Legalization)
      .AddEarlyModuleConservative("draw-runtime", DrawRuntime.Define).RunOnModule(module);
    if (optimize)
      new IrPassManager().InEarlyModulePhase(IrMiddleEndPhase.ArithmeticSimplification)
        .AddEarlyModuleConservative("pixel-runtime-inline", PixelRuntimeInlining.Run)
        .AddEarlyModuleConservative("poke-mode13-inline", PokeRuntimeInlining.Run).RunOnModule(module);
    CompleteSsaBoundary(module);
    pipeline().RunOnModule(module);

    if (optimize && Inliner.Run(module, optimizeForSize: optimizeForSize) > 0) {
      pipeline().RunOnModule(module);
      pipeline().RunOnModule(module);
    }

    if (optimize) {
      // The DOS runtime's number printers end in the same string print a literal goes to, which is
      // what makes rendering a constant at compile time exact on THIS target; it is not a claim about
      // any other runtime, so it runs here and not in Standard.
      ConstantNumericPrint.Run(module);
      ConstantInstrSpecialization.Run(module);
      // R4: the packed kernels are the DOS runtime's, sized to the target's SIMD, and a SPEED trade
      if (optimizeForSpeed && packedVectorBytes > 0)
        foreach (var function in module.Functions.ToList())   // a kernel declaration joins the list
          if (!function.IsDeclaration) {
            var changed = PackedLoopVectorization.Run(function, packedVectorBytes);
            changed += LoopUnroll.RunDeferredRuntimeVersions(function, packedVectorBytes);
            if (changed > 0) {
              SimplifyCfg.Run(function, !optimizeForSize);
              Dce.Run(function);
            }
          }
      // Independent byte classification uses ordinary native word loads/stores; dependent state
      // transitions remain scalar. Run before addresses are converted to stepped pointers.
      if (optimizeForSpeed)
        foreach (var function in module.Functions)
          FsmPackedClassification.Run(function);
      // O0120: after the fixed-point sweeps and packed kernels, split remaining scalar folds once.
      if (optimizeForSpeed && targetCost is { PreferMultipleAccumulators: true })
        foreach (var function in module.Functions)
          if (!function.IsDeclaration && MultipleAccumulators.Run(function, targetCost) > 0)
            Dce.Run(function);
      // stepped addresses are what this target's addressing modes want; after R4, which matches the
      // counter-indexed loop they replace
      foreach (var function in module.Functions)
        if (!function.IsDeclaration && AddressInduction.Run(function) > 0)
          Dce.Run(function);
      StringStackPromotion.Run(module);
      foreach (var function in module.Functions)
        if (!function.IsDeclaration) {
          var cost = targetCost ?? new TargetCost(CpuTier.I8086, CostObjective.Balanced);
          MemoryRoutineSpecialization.Run(function, cost);
          // Perform source-visible byte-store batching after the ordinary
          // optimizers have established constant values and pointer identities.
          // This pass only touches non-escaping stack buffers, never DIM AT.
          PrivateByteStorePacking.Run(function, cost);
        }
    }

    // Kept as a separate final sweep for now: this is the pre-cutover native ordering. Once exact-head
    // validation proves the centralized runner equivalent, redundancy can be tested and removed alone.
    if (optimize)
      foreach (var function in module.Functions)
        if (!function.IsDeclaration && SwitchFormation.Run(function) > 0) {
          SimplifyCfg.Run(function, !optimizeForSize);
          Dce.Run(function);
        }

    // Whole-program dead code: a procedure nothing calls or takes the address of any more - inlined
    // into every caller, or only ever reached from code that is itself gone - is removed, and what it
    // alone kept alive with it. Only where the module owns every procedure's callers: a unit exports
    // to callers that are not here, and a linked object may call one by name.
    if (optimize && module.OwnsProcedureAbi)
      GlobalDce.Run(module, removeGlobals: false, removeDeadStores: true);

    // O0282: with the call graph final, owned procedures may take their words in registers
    if (optimizeForSpeed)
      PrivateCallingConvention.Run(module);
    // Final layout follows every literal-producing fold. Earlier string transforms deliberately
    // operate on whole literal globals; consumers now receive ordinary pointer/length slices.
    if (optimize) {
      LiteralPooling.Run(module);
      // Keep the hardware write as a non-discardable runtime call throughout
      // ordinary IR optimization. Only immediately before native selection do
      // we form the segmented byte store, preserving its original observation.
      // POINT reads are also device observations: lower them only at the
      // final native boundary, not while GVN/DSE still run.
      PixelRuntimeReadLowering.Run(module);
      PixelRuntimeStoreLowering.Run(module, targetCost, packVideoStores);
      // O0121 runs after the last canonicalizing sweep, so reassociation cannot undo the tree.
      if (optimizeForSpeed && !optimizeForSize && targetCost is { PreferBalancedReductionTrees: true })
        foreach (var function in module.Functions)
          if (!function.IsDeclaration)
            ReductionTreeBalancing.Run(function, targetCost);
    }
  }

  /// <summary>
  /// Runs the hosted C/LLVM middle end. Optional parallel-loop preparation stays ahead of Standard,
  /// while final inlining and whole-program DCE stay after the same full-pipeline replay they had before.
  /// </summary>
  /// <param name="portableRuntime">
  /// Whether the module runs on the portable runtime (<c>Runtime/Portable</c>) - x86-32 and x64 - whose
  /// constant-needle searches, number printing and string entries the runtime-aware passes target, as
  /// they target the DOS runtime's in <see cref="RunNativeModule"/>. The C and LLVM writers link
  /// <c>runtime/pbc_rt.h</c> instead, which has no such searches.
  /// </param>
  public static void RunHostedModule(
      IrModule module,
      bool optimize,
      bool optimizeForSpeed = false,
      bool enableFpLookupTables = false,
      bool recoverIntegerArithmetic = false,
      bool parallelLoops = false,
      bool portableRuntime = false,
      bool roundedIeeeLookupTables = false,
      bool nativeX87LookupTables = false) {
    ArgumentNullException.ThrowIfNull(module);

    if (IrExtendedTypes.Find(module) is not null) {
      // LLVM can consume these values directly. Do not feed them to the scalar-only late sweeps.
      CompleteSsaBoundary(module);
      return;
    }

    var pipeline = optimize
      ? Standard(optimizeForSpeed: optimizeForSpeed, enableFpLookupTables: enableFpLookupTables,
          recoverIntegerArithmetic: recoverIntegerArithmetic, roundedIeeeLookupTables: roundedIeeeLookupTables,
          nativeX87LookupTables: nativeX87LookupTables, enableFpReductionSplitting: portableRuntime)
      : Legalize();

    if (parallelLoops) {
      foreach (var function in module.Functions) {
        if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
          continue;
        // Match the ordinary optimizing pipeline's recovery policy: PB promotes
        // narrow integer arithmetic to FP until the closing integer conversion.
        // Recover those trees before the hosted matcher, not after it.
        if (optimize && recoverIntegerArithmetic)
          IntegerRecovery.Run(function);
        Mem2Reg.Run(function);
        // Lowering widens integer literals explicitly, including the FOR bounds
        // and affine subscripts. Fold these before demanding constant progression
        // and affine addresses, without folding source conditions.
        InstCombine.RunForFaithfulSelection(function);
        Dce.Run(function);
        // FOR lowering separates the iteration body and the increment. The hosted
        // dependence consumers require the canonical straight-line latch.
        SimplifyCfg.Run(function);
      }
      ParallelPrefixScan.RunHosted(module);
      ParallelLoopVersioning.Run(module);
    }

    pipeline.RunOnModule(module);
    CompleteSsaBoundary(module);
    if (!optimize)
      return;

    pipeline.RunOnModule(module);
    Inliner.Run(module);
    pipeline.RunOnModule(module);
    pipeline.RunOnModule(module);

    if (portableRuntime) {
      ConstantNumericPrint.Run(module);
      ConstantInstrSpecialization.Run(module);
      StringStackPromotion.Run(module, allowNumeric: false);
      var flat = new TargetCost(CpuTier.I80386, optimizeForSpeed ? CostObjective.Speed : CostObjective.Balanced);
      foreach (var function in module.Functions)
        if (!function.IsDeclaration)
          MemoryRoutineSpecialization.Run(function, flat);
    }

    // SELECT CASE back together as a switch, for every writer and back end: each renders IrSwitch,
    // and which dispatch shape it becomes is theirs to choose
    foreach (var function in module.Functions)
      if (!function.IsDeclaration && SwitchFormation.Run(function) > 0) {
        SimplifyCfg.Run(function);
        Dce.Run(function);
      }
    GlobalDce.Run(module, removeDeadStores: true);
    // The same final literal layout as native emission, not an emitter-local string optimization.
    LiteralPooling.Run(module);
  }

  private static void CompleteSsaBoundary(IrModule module) {
    if (IrSsaFormationBoundary.TryComplete(module, out var errors))
      return;
    throw new InvalidOperationException("MIR to SSA boundary failed: " + string.Join("; ", errors));
  }

  /// <summary>
  /// Adapts a transform that does not currently consume analyses to the analysis-aware execution contract.
  /// Mutating transforms invalidate all cached facts; unchanged transforms preserve the complete cache.
  /// This is deliberately local to pipeline policy so no second legacy registration API can reappear.
  /// </summary>
  private static IrPassResult Conservative(Func<int> run) {
    var changes = run();
    return changes == 0 ? IrPassResult.Unchanged : IrPassResult.Changed(changes);
  }
}
