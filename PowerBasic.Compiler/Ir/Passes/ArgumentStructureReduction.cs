using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0280 — reduces fully visible read-only aggregate-pointer parameters to the scalar fields the callee uses.
///
/// <para>
/// Aggregate identity is reconstructed from whole-program pointer provenance rather than guessed from a
/// pointer type: local/global byte aggregates are concrete roots, constant GEPs preserve that root, and a
/// forwarded formal is accepted only when every visible caller recursively resolves to such storage.
/// </para>
/// <para>
/// BYVAL records are recognized by lowering's entry copy (<c>llvm.memcpy</c> into a private byte alloca).
/// Their selected fields are already a call-entry snapshot, so the copy can disappear. BYREF fields require
/// the stronger proof that no store or nested call can modify the selected concrete locations; the query is
/// location-sensitive across direct internal calls and uses <see cref="FunctionSummaries"/> to dismiss calls
/// proven not to write memory. Writable aggregate parameters remain O0281 territory.
/// </para>
/// </summary>
public sealed class ArgumentStructureReduction {

  private readonly int? _pointerBytes;

  private ArgumentStructureReduction(IrDataLayoutTarget? layout)
    => this._pointerBytes = layout is { PointerBits: 16 or 32 or 64 } ? layout.PointerBits / 8 : null;

  private readonly record struct ConcreteLocation(IrValue Root, ValueRange Offsets);

  private sealed record FieldRegion(long Offset, IrType Type, int Size) {
    public List<IrLoad> Loads { get; } = [];
    public List<IrGep> Addresses { get; } = [];
    public long End => this.Offset + this.Size;
  }

  private sealed record ParameterPlan(
    int Index,
    IrArgument Parameter,
    IReadOnlyList<FieldRegion> Regions,
    IrCall? CopyIn,
    IrAlloca? CopyStorage);

  private sealed record FunctionPlan(
    IrFunction Function,
    IReadOnlyList<IrCall> Calls,
    IReadOnlyList<ParameterPlan> Parameters);

  /// <summary>Scalarizes eligible aggregate parameters in <paramref name="module"/>.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    return Run(module, new IrModuleAnalysisManager(module)).Changes;
  }

  /// <summary>Analysis-aware module entry using the shared call graph and function summaries.</summary>
  public static IrModulePassResult Run(IrModule module, IrModuleAnalysisManager analyses)
    => Run(module, analyses, null);

  /// <summary>Analysis-aware entry with target-specific signature profitability.</summary>
  public static IrModulePassResult Run(IrModule module, IrModuleAnalysisManager analyses, IIrCallCostModel? costModel)
    => Run(module, analyses, costModel, null);

  /// <summary>Analysis-aware entry with an explicit target layout for pointer-sized descriptor fields.</summary>
  public static IrModulePassResult Run(IrModule module, IrModuleAnalysisManager analyses,
      IIrCallCostModel? costModel, IrDataLayoutTarget? layout) {
    ArgumentNullException.ThrowIfNull(module);
    ArgumentNullException.ThrowIfNull(analyses);
    if (!ReferenceEquals(module, analyses.Module))
      throw new ArgumentException("Module analysis manager belongs to a different module.", nameof(analyses));

    // The reduction is an ABI change: the callee stops taking a pointer and starts taking the fields
    // behind it, and only the direct calls in THIS module are rewritten to match. A consumer that can
    // still build a call from the source declaration therefore has to be able to turn it off.
    if (!module.OwnsProcedureAbi)
      return IrModulePassResult.Unchanged;

    return new ArgumentStructureReduction(layout).RunCore(module, analyses,
      costModel ?? IrDefaultCallCostModel.Instance);
  }

  private IrModulePassResult RunCore(IrModule module, IrModuleAnalysisManager analyses, IIrCallCostModel costModel) {
    var changed = 0;
    for (var progress = true; progress;) {
      progress = false;
      var callGraph = analyses.Get(IrModuleAnalyses.CallGraph);
      var summaries = analyses.Get(IrModuleAnalyses.FunctionSummaries);
      foreach (var function in module.Functions.ToList()) {
        if (BuildPlan(module, function, callGraph, summaries, costModel) is not { } plan)
          continue;

        Rewrite(plan);
        changed += plan.Parameters.Count;
        progress = true;

        // Signature and call-site rewrites invalidate both summaries and graph shape. Restart from
        // freshly computed module facts before considering another candidate in this same pass run.
        analyses.Invalidate(IrModulePreservedAnalyses.None);
        break;
      }
    }
    return changed == 0 ? IrModulePassResult.Unchanged : IrModulePassResult.Changed(changed);
  }

  private FunctionPlan? BuildPlan(
      IrModule module,
      IrFunction function,
      IrCallGraph callGraph,
      FunctionSummaries summaries,
      IIrCallCostModel costModel) {
    if (function.IsDeclaration || function.IsVarArgs || function.HasErrorHandler || function.HasInlineAsm
        || function.Name.Equals("main", StringComparison.OrdinalIgnoreCase)
        || !callGraph.IsFullyVisible(function))
      return null;

    var calls = callGraph.DirectCallsTo(function).ToList();
    if (calls.Count == 0)
      return null;

    var parameters = new List<ParameterPlan>();
    for (var i = 0; i < function.Parameters.Count; ++i)
      if (TryPlanParameter(module, function, function.Parameters[i], calls, callGraph, summaries, costModel) is { } parameter)
        parameters.Add(parameter);

    return parameters.Count == 0 ? null : new(function, calls, parameters);
  }

  private ParameterPlan? TryPlanParameter(
      IrModule module,
      IrFunction function,
      IrArgument parameter,
      IReadOnlyList<IrCall> calls,
      IrCallGraph callGraph,
      FunctionSummaries summaries,
      IIrCallCostModel costModel) {
    if (!parameter.Type.IsPointer || parameter.Type.AddressSpace != 0)
      return null;

    var readRoot = (IrValue)parameter;
    IrCall? copyIn = null;
    IrAlloca? copyStorage = null;
    var requiredBytes = 0L;
    if (TryFindByValCopyIn(function, parameter, out var copy, out var local, out var copiedBytes)) {
      copyIn = copy;
      copyStorage = local;
      readRoot = local;
      requiredBytes = copiedBytes;
    }

    if (!TryCollectRegions(readRoot, copyIn, out var regions)
        || regions.Count == 0
        || !costModel.PreferArgumentStructureReduction(regions.Select(region => region.Type).ToArray()))
      return null;

    regions.Sort((left, right) => left.Offset.CompareTo(right.Offset));
    if (copyIn is not null && (regions[^1].End > requiredBytes || !CopyPrecedesReads(function, copyIn, regions)))
      return null;
    requiredBytes = Math.Max(requiredBytes, regions[^1].End);
    foreach (var call in calls)
      if (!CanReadAtCallSite(module, callGraph, call, parameter.Index, requiredBytes))
        return null;

    // A BYVAL entry copy is already the snapshot this transformation materializes at the caller.
    // BYREF has no such snapshot: prove every selected concrete field remains unchanged for the call.
    if (copyIn is null
        && !FieldsStayUnmodified(module, function, parameter, regions, calls, callGraph, summaries))
      return null;

    return new(parameter.Index, parameter, regions, copyIn, copyStorage);
  }

  private bool TryFindByValCopyIn(IrFunction function, IrArgument parameter,
      out IrCall copy, out IrAlloca storage, out long copiedBytes) {
    copy = null!;
    storage = null!;
    copiedBytes = 0;
    if (parameter.Users.Count != 1 || parameter.Users[0] is not IrCall candidate
        || candidate.Callee is not IrFunction { IsDeclaration: true, Name: "llvm.memcpy.p0.p0.i32" }
        || candidate.ArgCount != 4
        || function.Entry is not { } entry || !ReferenceEquals(candidate.Parent, entry)
        || !ReferenceEquals(candidate.GetOperand(2), parameter)
        || candidate.GetOperand(1) is not IrAlloca local
        || !ReferenceEquals(local.Parent, entry)
        || !local.Allocated.SameStorage(IrType.I8) || local.Count <= 1
        || candidate.GetOperand(3) is not IrConstantInt size || size.Value != local.Count
        || candidate.GetOperand(4) is not IrConstantInt { Value: 0 }
        || !CopyPrefixIsSafe(function, entry, candidate))
      return false;

    copy = candidate;
    storage = local;
    copiedBytes = size.Value;
    return true;
  }

  private bool CopyPrefixIsSafe(IrFunction function, IrBasicBlock entry, IrCall copy) {
    // The source is in the caller, so writes to fresh callee-local storage cannot change it.
    // Unknown writes before the entry copy would make the promoted value an earlier snapshot.
    foreach (var instruction in entry.Instructions) {
      if (ReferenceEquals(instruction, copy))
        return true;
      if (!IrEffects.ForInstruction(instruction).DefinesMemory)
        continue;
      if (instruction is IrStore store && !store.IsPackedMode13Write
          && store.Pointer is IrAlloca slot && ReferenceEquals(slot.Parent?.Parent, function)
          && StorageBytes(store.Value.Type) is { } bytes && StorageExtent(slot) is { } extent && bytes <= extent)
        continue;
      if (instruction is IrCall { Callee: IrFunction { IsDeclaration: true, Name: "llvm.memcpy.p0.p0.i32" },
            ArgCount: 4 } other && other.GetOperand(1) is IrAlloca destination
          && ReferenceEquals(destination.Parent?.Parent, function)
          && other.GetOperand(3) is IrConstantInt size && size.Value >= 0
          && StorageExtent(destination) is { } capacity && size.Value <= capacity
          && other.GetOperand(4) is IrConstantInt { Value: 0 })
        continue;
      return false;
    }
    return false;
  }

  private static bool CopyPrecedesReads(IrFunction function, IrCall copy, IReadOnlyList<FieldRegion> regions) {
    var entry = function.Entry!;
    var beforeCopy = entry.Instructions.TakeWhile(instruction => !ReferenceEquals(instruction, copy)).ToHashSet();
    var dominators = IrDominators.Build(function);
    return dominators is not null && regions.SelectMany(region => region.Loads).All(load =>
      load.Parent is { } block && dominators.Dominates(entry, block) && !beforeCopy.Contains(load));
  }

  private bool TryCollectRegions(IrValue root, IrInstruction? ignoredUser, out List<FieldRegion> regions) {
    regions = [];
    var budget = 128;
    return CollectRegions(root, 0, ignoredUser, regions, [], ref budget);
  }

  private bool CollectRegions(IrValue root, long offset, IrInstruction? ignoredUser,
      List<FieldRegion> regions, List<IrGep> path, ref int budget) {
    if (--budget < 0)
      return false;
    foreach (var user in root.Users) {
      if (ReferenceEquals(user, ignoredUser))
        continue;
      switch (user) {
        case IrLoad load when ReferenceEquals(load.Pointer, root):
          if (!TryAddRegion(regions, offset, load, path))
            return false;
          break;
        case IrGep address when ReferenceEquals(address.BasePtr, root)
                                && TryGepOffset(address, out var delta)
                                && TryAdd(offset, delta, out var next) && next >= 0:
          if (address.Users.Count == 0)
            return false;
          path.Add(address);
          if (!CollectRegions(address, next, null, regions, path, ref budget))
            return false;
          path.RemoveAt(path.Count - 1);
          break;
        default:
          return false;
      }
    }
    return true;
  }

  private bool TryAddRegion(List<FieldRegion> regions, long offset, IrLoad load, IReadOnlyList<IrGep> path) {
    var size = SizeOf(load.Type);
    if (load.IsDeviceRead || size == 0 || offset < 0 || offset > int.MaxValue - size)
      return false;
    var end = offset + size;

    foreach (var region in regions) {
      if (region.Offset == offset) {
        if (region.Size != size || !region.Type.Equals(load.Type))
          return false;                               // one byte range cannot become two differently typed formals
        region.Loads.Add(load);
        foreach (var address in path.Reverse())
          if (!region.Addresses.Contains(address))
            region.Addresses.Add(address);
        return true;
      }
      if (offset < region.End && region.Offset < end)
        return false;                                 // overlapping fields preserve shared storage/UNION semantics
    }

    var added = new FieldRegion(offset, load.Type, size);
    added.Loads.Add(load);
    added.Addresses.AddRange(path.Reverse());
    regions.Add(added);
    return true;
  }

  private bool CanReadAtCallSite(
      IrModule module,
      IrCallGraph callGraph,
      IrCall call,
      int parameterIndex,
      long requiredBytes) {
    if (requiredBytes <= 0 || parameterIndex >= call.ArgCount
        || call.Parent?.Parent is not { } caller
        || caller.HasErrorHandler || caller.HasInlineAsm)
      return false;

    return TryResolveProvenance(module, callGraph, caller, call.GetOperand(parameterIndex + 1), [], out var locations)
      && locations.Count > 0
      && locations.All(location => IsValidAggregateLocation(location, requiredBytes));
  }

  private bool FieldsStayUnmodified(
      IrModule module,
      IrFunction function,
      IrArgument parameter,
      IReadOnlyList<FieldRegion> regions,
      IReadOnlyList<IrCall> calls,
      IrCallGraph callGraph,
      FunctionSummaries summaries) {
    foreach (var call in calls) {
      if (call.Parent?.Parent is not { } caller)
        return false;

      var bindings = BuildBindings(module, callGraph, function, call, caller);
      if (!bindings.TryGetValue(parameter, out var bases))
        return false;

      foreach (var region in regions) {
        if (!TryOffsetLocations(bases, ValueRange.Of(region.Offset), out var targets))
          return false;
        if (MayModifyLocations(module, function, bindings, targets, region.Type, summaries,
              new HashSet<IrFunction>(ReferenceEqualityComparer.Instance)))
          return false;
      }
    }
    return true;
  }

  private Dictionary<IrArgument, IReadOnlyList<ConcreteLocation>> BuildBindings(
      IrModule module,
      IrCallGraph callGraph,
      IrFunction callee,
      IrCall call,
      IrFunction caller) {
    var result = new Dictionary<IrArgument, IReadOnlyList<ConcreteLocation>>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < callee.Parameters.Count && i < call.ArgCount; ++i) {
      var parameter = callee.Parameters[i];
      if (!parameter.Type.IsPointer)
        continue;
      if (TryResolveProvenance(module, callGraph, caller, call.GetOperand(i + 1), [], out var locations))
        result[parameter] = locations;
    }
    return result;
  }

  /// <summary>
  /// Conservative location-sensitive mod query. Pure/read-only calls are discharged by the existing
  /// call-graph summary. Writable internal calls are inspected recursively with pointer formals mapped
  /// to the concrete objects supplied by this call site; unknown/external writes remain a wall.
  /// </summary>
  private bool MayModifyLocations(IrModule module, IrFunction function,
      IReadOnlyDictionary<IrArgument, IReadOnlyList<ConcreteLocation>> bindings,
      IReadOnlyList<ConcreteLocation> targets, IrType targetType, FunctionSummaries summaries,
      HashSet<IrFunction> active) {
    if (!active.Add(function))
      return summaries.For(function).WritesMemory;     // a writable recursive cycle stays conservative

    try {
      foreach (var instruction in function.AllInstructions)
        switch (instruction) {
          case IrStore store:
            if (store.IsPackedMode13Write || !TryResolveInContext(function, store.Pointer, bindings, out var writes)
                || LocationsMayOverlap(writes, store.Value.Type, targets, targetType))
              return true;
            break;

          case IrCall call:
            if (!MayCallModifyLocations(module, function, call, bindings, targets, targetType, summaries, active))
              continue;
            return true;

          default:
            if (IrEffects.ForInstruction(instruction).DefinesMemory)
              return true;
            break;
        }
      return false;
    } finally {
      active.Remove(function);
    }
  }

  private bool MayCallModifyLocations(IrModule module, IrFunction caller, IrCall call,
      IReadOnlyDictionary<IrArgument, IReadOnlyList<ConcreteLocation>> callerBindings,
      IReadOnlyList<ConcreteLocation> targets, IrType targetType, FunctionSummaries summaries,
      HashSet<IrFunction> active) {
    if (call.Callee is not IrFunction callee)
      return true;
    if (!summaries.For(callee).WritesMemory)
      return false;
    if (callee.IsDeclaration)
      return MayExternalCallModifyLocations(caller, call, callerBindings, targets, targetType);
    if (callee.HasErrorHandler || callee.HasInlineAsm || !module.Functions.Contains(callee))
      return true;

    var nested = new Dictionary<IrArgument, IReadOnlyList<ConcreteLocation>>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < callee.Parameters.Count && i < call.ArgCount; ++i) {
      var parameter = callee.Parameters[i];
      if (!parameter.Type.IsPointer)
        continue;
      if (TryResolveInContext(caller, call.GetOperand(i + 1), callerBindings, out var locations))
        nested[parameter] = locations;
    }
    return MayModifyLocations(module, callee, nested, targets, targetType, summaries, active);
  }

  private bool MayExternalCallModifyLocations(IrFunction caller, IrCall call,
      IReadOnlyDictionary<IrArgument, IReadOnlyList<ConcreteLocation>> bindings,
      IReadOnlyList<ConcreteLocation> targets, IrType targetType) {
    // These intrinsics write exactly the explicit destination range. No name-based assumptions
    // are made about other declarations or about volatile operations.
    if (call.Callee is not IrFunction callee
        || StorageBytes(targetType) is not { } targetBytes)
      return true;
    var known = callee.Name switch {
      "llvm.memcpy.p0.p0.i32" or "llvm.memset.p0.i32"
        => call.ArgCount == 4 && call.GetOperand(4) is IrConstantInt { Value: 0 },
      "rt_mem_copy" => call.ArgCount == 3,
      _ => false,
    };
    if (!known || call.GetOperand(3) is not IrConstantInt length
        || length.Value < 0 || length.Value > ushort.MaxValue)
      return true;
    if (length.Value == 0)
      return false;
    return !TryResolveInContext(caller, call.GetOperand(1), bindings, out var writes)
           || LocationsMayOverlap(writes, length.Value, targets, targetBytes);
  }

  private bool TryResolveInContext(IrFunction function, IrValue value,
      IReadOnlyDictionary<IrArgument, IReadOnlyList<ConcreteLocation>> bindings,
      out List<ConcreteLocation> locations) {
    locations = [];
    if (!TryDecomposePointer(value, out var root, out var offset))
      return false;

    switch (root) {
      case IrAlloca alloca when ReferenceEquals(alloca.Parent?.Parent, function):
        locations.Add(new(alloca, offset));
        return true;
      case IrGlobalVariable global:
        locations.Add(new(global, offset));
        return true;
      case IrArgument argument when ReferenceEquals(argument.Parent, function)
                                     && bindings.TryGetValue(argument, out var bound):
        return TryOffsetLocations(bound, offset, out locations);
      default:
        return false;
    }
  }

  /// <summary>
  /// Resolves a pointer to concrete local/global roots. A forwarded argument is valid only when every
  /// direct caller is visible and recursively resolves; a cycle without a concrete base is not proof.
  /// </summary>
  private bool TryResolveProvenance(
      IrModule module,
      IrCallGraph callGraph,
      IrFunction function,
      IrValue value,
      HashSet<IrArgument> active,
      out List<ConcreteLocation> locations) {
    locations = [];
    if (!TryDecomposePointer(value, out var root, out var offset))
      return false;

    switch (root) {
      case IrAlloca alloca when ReferenceEquals(alloca.Parent?.Parent, function):
        locations.Add(new(alloca, offset));
        return true;
      case IrGlobalVariable global:
        locations.Add(new(global, offset));
        return true;
      case IrArgument argument:
        if (!ReferenceEquals(argument.Parent, function) || !active.Add(argument)
            || !callGraph.IsFullyVisible(function))
          return false;
        try {
          var callers = callGraph.DirectCallsTo(function);
          if (callers.Count == 0)
            return false;
          foreach (var call in callers) {
            if (argument.Index >= call.ArgCount || call.Parent?.Parent is not { } caller
                || !TryResolveProvenance(
                  module, callGraph, caller, call.GetOperand(argument.Index + 1), active, out var incoming)
                || !TryOffsetLocations(incoming, offset, out var shifted))
              return false;
            locations.AddRange(shifted);
          }
          return locations.Count > 0;
        } finally {
          active.Remove(argument);
        }
      default:
        return false;
    }
  }

  private bool TryDecomposePointer(IrValue value, out IrValue root, out ValueRange offset) {
    var budget = 128;
    return TryDecomposePointer(value, out root, out offset, ref budget);
  }

  private bool TryDecomposePointer(IrValue value, out IrValue root, out ValueRange offset,
      ref int budget) {
    root = value;
    offset = ValueRange.Of(0);
    // Bound the entire walk, not just its depth: shared phi/select graphs can branch repeatedly.
    if (!value.Type.IsPointer || value.Type.AddressSpace != 0 || --budget < 0)
      return false;

    switch (value) {
      case IrCast { Op: IrCastOp.BitCast } cast when cast.Value.Type.Equals(cast.Type):
        return TryDecomposePointer(cast.Value, out root, out offset, ref budget);
      case IrCast { Op: IrCastOp.IntToPtr, Value: IrCast { Op: IrCastOp.PtrToInt } bits }
          when bits.Type.Equals(IrType.U64) && bits.Value.Type.Equals(value.Type):
        // All supported ordinary pointer representations fit in 64 bits.
        return TryDecomposePointer(bits.Value, out root, out offset, ref budget);
      case IrGep gep:
        if (!TryDecomposePointer(gep.BasePtr, out root, out var basis, ref budget)
            || !TryGepRange(gep, out var displacement))
          return false;
        offset = basis.Add(displacement);
        return IsBoundedOffset(offset);
      case IrLoad load when TryFindPointerDefinition(load, out var definition):
        return TryDecomposePointer(definition, out root, out offset, ref budget);
      case IrSelect select:
        return TryMergePointers([select.IfTrue, select.IfFalse], ref budget, out root, out offset);
      case IrPhi phi:
        return TryMergePointers(phi.Operands, ref budget, out root, out offset);
      default:
        return value is IrAlloca or IrGlobalVariable or IrArgument;
    }
  }

  private bool TryMergePointers(IEnumerable<IrValue> incoming, ref int budget,
      out IrValue root, out ValueRange offsets) {
    root = null!;
    offsets = ValueRange.Bottom;
    foreach (var value in incoming) {
      if (!TryDecomposePointer(value, out var candidate, out var range, ref budget)
          || root is not null && !ReferenceEquals(root, candidate))
        return false;
      root = candidate;
      offsets = offsets.Join(range);
    }
    return root is not null && IsBoundedOffset(offsets);
  }

  private static bool IsBoundedOffset(ValueRange range)
    => !range.IsEmpty && range.Lo >= int.MinValue && range.Hi <= int.MaxValue;

  private bool TryGepRange(IrGep gep, out ValueRange range) {
    range = ValueRange.Top;
    if (TryGepOffset(gep, out var constant)) {
      range = ValueRange.Of(constant);
      return IsBoundedOffset(range);
    }
    if (gep.ByteOffset is IrConstantInt || gep.Parent is not { Parent: { } function } block
        || IrRangeAnalysis.Build(function) is not { } analysis)
      return false;
    if (GepStride(gep) is not { } bytes)
      return false;
    var index = analysis.RangeAt(gep.ByteOffset, block);
    if (!IsUnambiguousIndex(gep.ByteOffset.Type, index))
      return false;
    range = index.Multiply(ValueRange.Of(bytes));
    return IsBoundedOffset(range);
  }

  private static bool TryFindPointerDefinition(IrLoad load, out IrValue definition) {
    definition = null!;
    if (load.IsDeviceRead || load.Pointer is not IrAlloca { Count: 1 } cell
        || !cell.Allocated.Equals(load.Type) || load.Parent?.Parent is not { } function
        || function.HasErrorHandler || function.HasInlineAsm
        || !ReferenceEquals(cell.Parent?.Parent, function))
      return false;

    // No hidden alias of the pointer cell may reach a store or an opaque call.
    foreach (var user in cell.Users)
      if (user is not IrLoad read || !ReferenceEquals(read.Pointer, cell)) {
        if (user is not IrStore write || !ReferenceEquals(write.Pointer, cell)
            || ReferenceEquals(write.Value, cell) || write.IsPackedMode13Write)
          return false;
      }

    var memory = IrMemorySsa.Build(function);
    if (memory.AccessFor(load) is null
        || memory.GetClobberingAccess(load) is not IrMemoryDef { Instruction: IrStore store }
        || !ReferenceEquals(store.Pointer, cell) || !store.Value.Type.Equals(load.Type))
      return false;
    definition = store.Value;
    return true;
  }

  private bool TryGepOffset(IrGep gep, out long offset) {
    offset = 0;
    if (gep.ByteOffset is not IrConstantInt index
        || !IsUnambiguousIndex(index.Type, ValueRange.Of(index.Value))
        || GepStride(gep) is not { } elementBytes)
      return false;
    try {
      offset = checked(index.Value * elementBytes);
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  // LLVM sign-extends GEP indices; the C writer uses the declared signedness.
  // A value outside their common mathematical range cannot prove a portable displacement.
  private static bool IsUnambiguousIndex(IrType type, ValueRange range) {
    if (!type.IsInteger || type.Bits is < 1 or > 64 || range.IsEmpty)
      return false;
    if (type.IsUnsigned && range.Lo < 0)
      return false;
    if (type.Bits == 64)
      return true;
    var limit = 1L << (type.Bits - 1);
    return range.Lo >= -limit && range.Hi < limit;
  }

  private int? GepStride(IrGep gep) {
    if (gep.ElementType is not { } type)
      return 1;
    // The packed storage width is not an ABI allocation stride for types such as x87 f80.
    var size = StorageBytes(type);
    return size is 1 or 2 or 4 or 8 or 16 or 32 or 64 ? size : null;
  }

  private bool IsValidAggregateLocation(ConcreteLocation location, long requiredBytes) {
    if (location.Offsets.Lo < 0 || requiredBytes <= 0
        || !TryAdd(location.Offsets.Hi, requiredBytes, out var end))
      return false;
    return location.Root is IrAlloca { Count: > 1 } or IrGlobalVariable { Count: > 1 }
           && StorageExtent(location.Root) is { } extent && end <= extent;
  }

  private long? StorageExtent(IrValue root) => root switch {
    IrAlloca { Count: > 0 } alloca when StorageBytes(alloca.Allocated) is { } bytes
      => (long)alloca.Count * bytes,
    IrGlobalVariable { Bytes: null, Count: > 0 } global
      when StorageBytes(global.ValueType) is { } bytes
      => (long)global.Count * bytes,
    _ => null,
  };

  private bool LocationsMayOverlap(IReadOnlyList<ConcreteLocation> writes, IrType writeType,
      IReadOnlyList<ConcreteLocation> targets, IrType targetType)
    => StorageBytes(writeType) is not { } w
       || StorageBytes(targetType) is not { } t
       || LocationsMayOverlap(writes, w, targets, t);

  private bool LocationsMayOverlap(IReadOnlyList<ConcreteLocation> writes, long writeBytes,
      IReadOnlyList<ConcreteLocation> targets, long targetBytes) {
    foreach (var write in writes) {
      if (write.Offsets.Lo < 0 || StorageExtent(write.Root) is not { } extent
          || !TryAdd(write.Offsets.Hi, writeBytes, out var writeEnd) || writeEnd > extent)
        return true;
      foreach (var target in targets) {
        if (!ReferenceEquals(write.Root, target.Root))
          continue;
        if (!TryAdd(target.Offsets.Hi, targetBytes, out var targetEnd))
          return true;
        if (write.Offsets.Lo < targetEnd && target.Offsets.Lo < writeEnd)
          return true;
      }
    }
    return false;
  }

  private static bool TryOffsetLocations(IReadOnlyList<ConcreteLocation> source, ValueRange delta,
      out List<ConcreteLocation> shifted) {
    shifted = new List<ConcreteLocation>(source.Count);
    foreach (var location in source) {
      var offsets = location.Offsets.Add(delta);
      if (!IsBoundedOffset(offsets)) {
        shifted = [];
        return false;
      }
      shifted.Add(new(location.Root, offsets));
    }
    return true;
  }

  private static bool TryAdd(long left, long right, out long result) {
    try {
      result = checked(left + right);
      return true;
    } catch (OverflowException) {
      result = 0;
      return false;
    }
  }

  private int? StorageBytes(IrType type)
    => type.IsPointer ? this._pointerBytes : IrAliasAnalysis.StorageBytes(type);

  private int SizeOf(IrType type) => StorageBytes(type) ?? 0;

  private static void Rewrite(FunctionPlan plan) {
    RewriteCalls(plan);
    RewriteSignatureAndBody(plan);
  }

  private static void RewriteCalls(FunctionPlan plan) {
    var replacements = plan.Parameters.ToDictionary(parameter => parameter.Index);
    foreach (var call in plan.Calls) {
      var block = call.Parent!;
      var arguments = new List<IrValue>();
      for (var i = 0; i < plan.Function.Parameters.Count; ++i) {
        var original = call.GetOperand(i + 1);
        if (!replacements.TryGetValue(i, out var parameter)) {
          arguments.Add(original);
          continue;
        }

        foreach (var region in parameter.Regions) {
          IrValue address = original;
          if (region.Offset != 0)
            address = block.InsertBefore(new IrGep(
              original, new IrConstantInt(IrType.I32, region.Offset)), call);
          arguments.Add(block.InsertBefore(new IrLoad(region.Type, address), call));
        }
      }

      var replacement = block.InsertBefore(new IrCall(call.Type, plan.Function, arguments, call.Convention) {
        Name = call.Name,
        FastMathFlags = call.FastMathFlags,
      }, call);
      call.ReplaceAllUsesWith(replacement);
      call.EraseFromParent();
    }
  }

  private static void RewriteSignatureAndBody(FunctionPlan plan) {
    var replacements = plan.Parameters.ToDictionary(parameter => parameter.Index);
    var fresh = new List<IrArgument>();

    for (var i = 0; i < plan.Function.Parameters.Count; ++i) {
      var original = plan.Function.Parameters[i];
      if (!replacements.TryGetValue(i, out var parameter)) {
        var replacement = new IrArgument(original.Type, fresh.Count, original.Name);
        original.ReplaceAllUsesWith(replacement);
        fresh.Add(replacement);
        continue;
      }

      foreach (var region in parameter.Regions) {
        var scalar = new IrArgument(region.Type, fresh.Count, ScalarName(original, region.Offset));
        fresh.Add(scalar);
        foreach (var load in region.Loads)
          load.ReplaceAllUsesWith(scalar);
      }
    }

    foreach (var parameter in plan.Parameters) {
      foreach (var region in parameter.Regions) {
        foreach (var load in region.Loads)
          if (load.Parent is not null)
            load.EraseFromParent();
      }

      var addresses = parameter.Regions.SelectMany(region => region.Addresses).Distinct().ToList();
      for (var progress = true; progress;) {
        progress = false;
        foreach (var address in addresses)
          if (address.Parent is not null && address.HasNoUsers) {
            address.EraseFromParent();
            progress = true;
          }
      }

      if (parameter.CopyIn is { Parent: not null } copy)
        copy.EraseFromParent();
      if (parameter.CopyStorage is { Parent: not null, HasNoUsers: true } storage)
        storage.EraseFromParent();
    }

    plan.Function.ReplaceParameters(fresh);
    plan.Function.SignatureRewritten = true;
  }

  private static string ScalarName(IrArgument parameter, long offset) {
    var stem = parameter.Name ?? $"arg{parameter.Index}";
    return $"{stem}.{offset}";
  }
}
