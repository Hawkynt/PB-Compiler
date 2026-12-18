namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>Shared identities for function analyses used across optimization passes.</summary>
public static class IrAnalyses {

  /// <summary>Proven DOS DEF SEG settings at instruction boundaries.</summary>
  public static IrAnalysisKey<IrDefaultSegmentAnalysis> DefaultSegments { get; } =
    new("default-segments", static (function, _) => new IrDefaultSegmentAnalysis(function));

  /// <summary>Proven DOS screen modes at instruction boundaries.</summary>
  public static IrAnalysisKey<IrScreenModeAnalysis> ScreenModes { get; } =
    new("screen-modes", static (function, analyses) =>
      new IrScreenModeAnalysis(function, analyses.Get(DefaultSegments)));

  /// <summary>CFG dominators and dominance frontiers.</summary>
  public static IrAnalysisKey<IrDominators?> Dominators { get; } =
    new("dominators", static (function, _) => IrDominators.Build(function), IrAnalysisSets.Cfg);

  /// <summary>CFG post-dominators and post-dominance frontiers.</summary>
  public static IrAnalysisKey<IrPostDominators?> PostDominators { get; } =
    new("post-dominators", static (function, _) => IrPostDominators.Build(function), IrAnalysisSets.Cfg);

  /// <summary>Natural-loop forest derived from the function CFG and dominators.</summary>
  public static IrAnalysisKey<IrLoopAnalysis> Loops { get; } =
    new("loops", static (function, analyses) =>
      IrLoopAnalysis.Build(function, analyses.Get(Dominators)), IrAnalysisSets.Cfg);

  /// <summary>Additive loop recurrences and exact canonical trip counts.</summary>
  public static IrAnalysisKey<IrScalarEvolution> ScalarEvolution { get; } =
    new("scalar-evolution", static (function, analyses) =>
      IrScalarEvolution.Build(function, analyses.Get(Loops)));

  /// <summary>Associative integer reductions over natural loops.</summary>
  public static IrAnalysisKey<IrReductionAnalysis> Reductions { get; } =
    new("reductions", static (_, analyses) =>
      new IrReductionAnalysis(analyses.Get(Loops), analyses.Get(Dominators)));

  /// <summary>Branch-refined integer range facts derived from SSA and dominance.</summary>
  public static IrAnalysisKey<IrRangeAnalysis?> Ranges { get; } =
    new("ranges", static (function, analyses) =>
      IrRangeAnalysis.Build(function, analyses.Get(Dominators),
        function.AllInstructions.Any(static instruction => instruction is IrLoad { Type.IsInteger: true })
          && !function.HasErrorHandler && !function.HasInlineAsm ? analyses.Get(Arrays) : null,
        analyses.Get(StringDefinitions), analyses.EntryRanges,
        function.AllInstructions.Any(i => i is IrCall call && ReferenceEquals(call.Callee, function))
          ? analyses.ModuleAnalyses?.Get(IrModuleAnalyses.RecursiveArgumentEvolution) : null));

  /// <summary>Reaching array element and descriptor definitions, shared with integer ranges.</summary>
  public static IrAnalysisKey<IrArrayFactAnalysis> Arrays { get; } =
    new("array-facts", static (function, analyses) => new IrArrayFactAnalysis(function,
      analyses.Get(MemorySsa), analyses.Get(PointerIdentity), analyses.Get(Dominators), analyses.Get(PointerEscape),
      analyses.Get(AllocationSites)));

  // Range solving may consume definition-only string facts, but not the range-refined version
  // below: that version in turn depends on the completed integer range solution.
  internal static IrAnalysisKey<IrStringFactAnalysis> StringDefinitions { get; } =
    new("string-definitions", static (function, _) => new IrStringFactAnalysis(function, ranges: null));

  /// <summary>Length and known-byte facts for owned string SSA handles.</summary>
  public static IrAnalysisKey<IrStringFactAnalysis> Strings { get; } =
    new("string-facts", static (function, analyses) => new IrStringFactAnalysis(function,
      analyses.Get(Ranges), analyses.Get(MemorySsa)));

  /// <summary>Floating domains adapted from the shared integer range facts.</summary>
  public static IrAnalysisKey<FpDomainAnalysis?> FpDomains { get; } =
    new("fp-domains", static (function, analyses) =>
      FpDomainAnalysis.Build(function, analyses.Get(Ranges)));

  /// <summary>Known-zero/known-one facts for integer SSA values.</summary>
  public static IrAnalysisKey<IrKnownBitsAnalysis> KnownBits { get; } =
    new("known-bits", static (function, _) => new IrKnownBitsAnalysis(function));

  /// <summary>Explicit-guard pointer nullness derived from CFG dominance.</summary>
  public static IrAnalysisKey<IrNullnessAnalysis> Nullness { get; } =
    new("nullness", static (_, analyses) => new IrNullnessAnalysis(analyses.Get(Dominators)));

  /// <summary>Pointer low-bit alignment derived from explicit arithmetic and dominating guards.</summary>
  public static IrAnalysisKey<IrAlignmentAnalysis> Alignment { get; } =
    new("alignment", static (_, analyses) => new IrAlignmentAnalysis(analyses.Get(Dominators)));

  /// <summary>SSA congruences reduced against independently cached range and known-bit facts.</summary>
  public static IrAnalysisKey<IrCongruenceAnalysis> Congruences { get; } =
    new("congruences", static (function, analyses) =>
      new IrCongruenceAnalysis(function, analyses.Get(Ranges), analyses.Get(KnownBits)));

  /// <summary>Shared program-point facade over reduced integer facts and pointer domains.</summary>
  public static IrAnalysisKey<IrValueFacts> Facts { get; } =
    new("value-facts", static (_, analyses) => new IrValueFacts(
      analyses.Get(Congruences),
      analyses.Get(Nullness),
      analyses.Get(Alignment)));

  /// <summary>Pointer root/object identity shared by alias and memory analyses.</summary>
  public static IrAnalysisKey<IrPointerIdentityAnalysis> PointerIdentity { get; } =
    new("pointer-identity", static (_, _) => new IrPointerIdentityAnalysis());

  /// <summary>Live runtime allocation sites through SSA and private descriptor copies.</summary>
  public static IrAnalysisKey<IrAllocationSiteAnalysis> AllocationSites { get; } =
    new("allocation-sites", static (function, analyses) => new IrAllocationSiteAnalysis(function,
      analyses.Get(MemorySsa), analyses.Get(PointerIdentity), analyses.Get(PointerEscape)));

  /// <summary>Conservative pointer capture/escape facts over explicit derived-pointer use graphs.</summary>
  public static IrAnalysisKey<IrPointerEscapeAnalysis> PointerEscape { get; } =
    new("pointer-escape", static (_, _) => new IrPointerEscapeAnalysis());

  /// <summary>
  /// Shared memory read/write projection. Module-owned runs refine direct internal calls through cached
  /// function summaries; standalone function runs conservatively keep those calls opaque.
  /// </summary>
  public static IrAnalysisKey<IrModRefAnalysis> ModRef { get; } =
    new("mod-ref", static (_, analyses) => new IrModRefAnalysis(
      analyses.ModuleAnalyses?.Get(IrModuleAnalyses.FunctionSummaries)));

  /// <summary>SSA overlay for memory definitions, uses and merge points.</summary>
  public static IrAnalysisKey<IrMemorySsa> MemorySsa { get; } =
    new("memory-ssa", static (function, analyses) =>
      IrMemorySsa.Build(
        function,
        analyses.Get(Dominators),
        analyses.Get(ModRef),
        analyses.Get(PointerIdentity)));
}
