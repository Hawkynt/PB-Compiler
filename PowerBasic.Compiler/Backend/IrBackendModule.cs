using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Runtime.Portable;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Backend.Targets;

namespace PowerBasic.Compiler.Backend;

/// <summary>The single shared compilation product consumed by all target emitters.</summary>
public sealed class IrBackendModule {
  private IrBackendModule(IrModule module, IrBackendOptions options) {
    this.Module = module;
    this.Options = options;
  }

  public IrModule Module { get; }
  public IrBackendOptions Options { get; }
  public IrMachineModule? Machine { get; private set; }
  internal IrProfileSites? ProfileSites { get; private init; }

  /// <summary>Completes the explicit Low IR → Machine SSA → Machine IR boundary.</summary>
  public bool TryLowerMachine(out IReadOnlyList<string> errors) {
    var target = IrBackendTargetContract.SelectionTarget(Options);
    if (Options.Target != IrBackendTarget.X86_16) {
      errors = [$"target '{Options.Target}' is not lowered through x86 machine IR"];
      return false;
    }
    if (!IrMachinePipeline.TryLower(this.Module, target, out var machine, out errors))
      return false;
    this.Machine = machine;
    return true;
  }

  /// <summary>Segment and offset as one address on a target with no segments - the program's and the runtime's alike.</summary>
  private static void FlattenFarPointers(IrModule module, IrBackendTarget target) {
    if (target is IrBackendTarget.X86_32 or IrBackendTarget.X64 or IrBackendTarget.Mos6502)
      FarPointerFlattening.Run(module, conventionalMemory: target is not IrBackendTarget.Mos6502);
  }

  public static IrBackendModule? TryCompile(
      SemanticModel model,
      IrBackendOptions? options,
      out string? declinedBecause) {
    ArgumentNullException.ThrowIfNull(model);
    options ??= new();
    // BASICA/GW-BASIC text control cannot reach is never parsed, here as in the DOS build
    var unreachableDeferred = model.Dialect.IsGwBasica()
      ? CodeGen.CodeGenerator.UnreachableDeferredSource(model.MainBody, new ConstantFolder(model.Equates, model.EnumMembers))
      : null;
    var module = IrLowering.TryLowerModule(model,
      flatArrayDescriptors: options.Target is not (IrBackendTarget.X86_16 or IrBackendTarget.PowerBasic35),
      unreachableDeferred, out declinedBecause);
    if (module is null)
      return null;
    if (options.LinkedModules.Count > 0) {
      try {
        module = IrModuleLinker.Link(module, options.LinkedModules);
      } catch (IrLinkException exception) {
        declinedBecause = $"$LINK: {exception.Message}";
        return null;
      }
    }

    module.Profile = options.Profile;
    if (options.Target != IrBackendTarget.Llvm
        && !IrExtendedLegalization.TryRun(module, out declinedBecause))
      return null;
    var profileSites = options.CollectProfile ? IrProfileSites.Capture(module) : null;
    module.Profile = options.Profile;
    // The capacity proof is specific to the closed DOS runtime's separate heaps.
    // Other emitters and linked modules cannot inherit that resource contract.
    module.AllocationSinkingDenied |= options.Target != IrBackendTarget.X86_16
      || options.LinkedModules.Count != 0 || options.PortableRuntimeHeapBytes is not null;
    module.AsciiOnly = model.AsciiOnly;
    // The flat native writer reserves each private data label from IrGlobalVariable.ValueType/Count.
    // DOS uses a separate bound-source layout, and C/LLVM expose linkable global symbols. Claim
    // ownership only for the closed native program, before runtime generation and ASM lifting can
    // obscure source-level physical address observations.
    module.OwnsGlobalStorageLayout = options.Target is IrBackendTarget.X86_32 or IrBackendTarget.X64
      && options.PortableRuntimeHeapBytes is not null
      && module.ProcedureLoweringDeclines.Count == 0
      && module.Functions.All(function =>
        (!function.IsDeclaration || StorageNarrowing.IsRuntimeName(function.Name))
        && !StorageNarrowing.HasRawAddressObservation(function));
    // The same closed native consumer also allocates and zeroes private source frame slots.
    module.OwnsFrameStorageLayout = module.OwnsGlobalStorageLayout;
    // Decide before the portable runtime introduces its own raw-address operations.
    var placeHotLiterals = !options.OptimizeForSize && options.LinkedModules.Count == 0
      && options.PortableRuntimeHeapBytes is not null
      && options.Target is (IrBackendTarget.X86_32 or IrBackendTarget.X64 or IrBackendTarget.Mos6502)
      && LiteralPoolPlacement.CanPlace(module);
    // x86 inline assembly as IR, for every target that does not assemble x86 text itself: x86-16
    // assembles and emulates it, and the BASIC writer gives the text back as it was
    if (options.Target is not (IrBackendTarget.X86_16 or IrBackendTarget.PowerBasic35)
        && !InlineAsmLifting.TryRun(module, out var notLifted,
          segmentedMemory: options.Target is IrBackendTarget.X86_32 or IrBackendTarget.X64 or IrBackendTarget.Mos6502)) {
      declinedBecause = notLifted;
      return null;
    }
    // a flat machine's code address does not fit the offset half of a PB code pointer, nor a hosted one's its 32 bits
    if (options.Target is not (IrBackendTarget.X86_16 or IrBackendTarget.PowerBasic35)) {
      // a jump to a procedure's address: the native runtimes stop with error 51, a hosted one has no such stop
      if (options.Target is IrBackendTarget.C or IrBackendTarget.Llvm
          && module.Functions.Any(function => function.AllInstructions.Any(i => i is IrIndirectBr { Targets.Count: 0 }))) {
        declinedBecause = "GOTO DWORD or GOSUB DWORD where no label's address is taken";
        return null;
      }
      ComputedJumpOrdinals.Run(module);
      ProcedureOrdinals.Run(module);
    }
    // MBF cells convert through the portable runtime's routines, the DOS runtime's twins
    if (options.Target is IrBackendTarget.X86_32 or IrBackendTarget.X64 or IrBackendTarget.Mos6502
        && options.PortableRuntimeHeapBytes is not null
        && MbfStorageConversion.Run(module) is { } mbfDeclined) {
      declinedBecause = mbfDeclined;
      return null;
    }
    module.AddressesDataBySegment = options.Target is IrBackendTarget.X86_32 or IrBackendTarget.X64
      && options.PortableRuntimeHeapBytes is not null && FarPointerFlattening.AddressesDataBySegment(module);
    if (options.PortableRuntimeHeapBytes is { } heap) {
      // Only O0290's private producer candidates need to be seen before the runtime is defined.
      // Keep ordinary console/file/string routines on their established early-definition path.
      if (options.Optimize)
        LoopTemporaryReuse.RunBeforePortableRuntime(module);
      PortableRuntime.Define(module, heap, cleanUp: false, options.PortableRuntimeIndexBits, options.PortableRuntimeSoftMath);
    }
    FlattenFarPointers(module, options.Target);
    if (options.Target is IrBackendTarget.C or IrBackendTarget.Llvm or IrBackendTarget.PowerBasic35
        or IrBackendTarget.X86_32 or IrBackendTarget.X64)
      IrMiddleEndPipeline.RunHostedModule(module, options.Optimize, options.OptimizeForSpeed,
        options.EnableFpLookupTables, options.RecoverIntegerArithmetic,
        options.PrepareParallelLoops && options.Target is (IrBackendTarget.C or IrBackendTarget.Llvm),
        portableRuntime: options.PortableRuntimeHeapBytes is not null,
        gpuOffload: options.PrepareGpuOffload && options.Target is (IrBackendTarget.C or IrBackendTarget.Llvm),
        optimizeForSize: options.OptimizeForSize,
        prepareScatterStores: options.Target is (IrBackendTarget.X86_32 or IrBackendTarget.X64)
          && options.RuntimeTarget.HasAvx512,
        roundedIeeeLookupTables: options.Target == IrBackendTarget.Llvm,
        nativeX87LookupTables: options.Target is IrBackendTarget.X86_32 or IrBackendTarget.X64,
        pointerBits: options.Target switch { IrBackendTarget.X86_32 => 32, IrBackendTarget.X64 => 64, _ => null },
        placeHotLiterals: placeHotLiterals);
    else if (options.Target is IrBackendTarget.X86_16 or IrBackendTarget.Mos6502)
      IrMiddleEndPipeline.RunNativeModule(module, options.Optimize, options.OptimizeForSpeed,
        options.OptimizeForSize, minimumIntegerStorageBits: 16,
        recoverIntegerArithmetic: options.RecoverIntegerArithmetic, pointerBits: 16,
        nativeX87LookupTables: options.Target == IrBackendTarget.X86_16,
        legalizeQwords: options.Target == IrBackendTarget.X86_16,
        enableWordFill: options.Target == IrBackendTarget.X86_16, placeHotLiterals: placeHotLiterals);
    else {
      declinedBecause = $"target '{options.Target}' has no emitter yet";
      return null;
    }

    if (options.PortableRuntimeHeapBytes is { } lateHeap)
      PortableRuntime.Define(module, lateHeap, cleanUp: true, options.PortableRuntimeIndexBits, options.PortableRuntimeSoftMath);
    FlattenFarPointers(module, options.Target);

    // VEX gather is not executable in DOS real-address mode. Only the flat x64 emitter
    // implements the guarded AVX2 lookup kernel; other consumers keep the scalar IR.
    if (options.Target == IrBackendTarget.X64 && options.Optimize && options.OptimizeForSpeed)
      foreach (var function in module.Functions.ToList())
        if (!function.IsDeclaration && PackedLoopVectorization.RunGather(function) > 0) {
          SimplifyCfg.Run(function);
          Dce.Run(function);
        }

    var errors = IrVerifier.Verify(module);
    if (errors.Count != 0) {
      declinedBecause = "optimized IR failed verification: " + string.Join("; ", errors);
      return null;
    }

    if (!module.TryAdvanceRepresentationStage(IrRepresentationStage.OptimizedSsa, out var stageError)) {
      declinedBecause = stageError;
      return null;
    }
    if (!IrLowIrLegalization.TryLegalize(module, out var legalizationErrors)) {
      declinedBecause = "optimized IR failed Low IR legalization: " + string.Join("; ", legalizationErrors);
      return null;
    }
    if (module.RepresentationStage < IrBackendTargetContract.RequiredInputStage(options.Target))
      throw new InvalidOperationException($"target '{options.Target}' requires {IrBackendTargetContract.RequiredInputStage(options.Target)}");

    return new(module, options) { ProfileSites = profileSites };
  }
}
