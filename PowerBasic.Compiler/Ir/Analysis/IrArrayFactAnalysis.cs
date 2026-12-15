namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Facts about explicit array storage and descriptor fields. MemorySSA, rather than a variable's
/// name or original declaration, identifies the reaching definition after DIM, REDIM or a write.
/// Unknown aliases and incompatible memory merges give no answer.
/// </summary>
public sealed class IrArrayFactAnalysis {
  private readonly IrMemorySsa _memory;
  private readonly IrPointerIdentityAnalysis _identities;
  private readonly IrDominators? _dominators;
  private readonly bool _enabled;
  private readonly Dictionary<IrLoad, IrValue?> _values = new(ReferenceEqualityComparer.Instance);

  internal IrArrayFactAnalysis(IrFunction function, IrMemorySsa memory,
      IrPointerIdentityAnalysis identities, IrDominators? dominators) {
    this._memory = memory;
    this._identities = identities;
    this._dominators = dominators;
    this._enabled = !function.HasInlineAsm && !function.HasErrorHandler;
  }

  /// <summary>
  /// Physical zero-based element bounds of fixed IR storage. Source lower bounds are separate
  /// operands of the lowered check; a physical offset must not be mistaken for a BASIC subscript.
  /// </summary>
  public ValueRange? StorageBounds(IrValue storage) {
    ArgumentNullException.ThrowIfNull(storage);
    var count = storage switch {
      IrAlloca slot => slot.Count,
      IrGlobalVariable global => global.Count,
      _ => 0,
    };
    return count > 0 ? new ValueRange(0, count - 1) : null;
  }

  /// <summary>Inclusive source dimension bounds from the lower and extent operands of a descriptor.</summary>
  public ValueRange? DimensionBounds(IrValue lower, IrValue extent) {
    ArgumentNullException.ThrowIfNull(lower);
    ArgumentNullException.ThrowIfNull(extent);
    if (this.Constant(lower) is not { } lo || this.Constant(extent) is not { } size
        || size <= 0 || lo > long.MaxValue - (size - 1))
      return null;
    return new(lo, lo + (size - 1));
  }

  /// <summary>Known integer element contents at the load, or the entire type range if unknown.</summary>
  public ValueRange ElementRange(IrLoad load) {
    ArgumentNullException.ThrowIfNull(load);
    return this.StoredValue(load) is IrConstantInt constant
      ? ValueRange.Of(constant.Value).Fit(load.Type) : ValueRange.OfType(load.Type);
  }

  /// <summary>Reaching same-type value, including zero from a proven fresh zeroing allocation.</summary>
  internal IrValue? StoredValue(IrLoad load) {
    if (!this._enabled || !load.Type.IsInteger || load.IsDeviceRead)
      return null;
    if (this._values.TryGetValue(load, out var cached))
      return cached;
    var value = this.FindStoredValue(load);
    this._values.Add(load, value);
    return value;
  }

  private long? Constant(IrValue value) => value switch {
    IrConstantInt c => c.Value,
    IrLoad load when this.StoredValue(load) is IrConstantInt c => c.Value,
    _ => null,
  };

  private IrValue? FindStoredValue(IrLoad load) {
    if (this._memory.AccessFor(load) is null || load.Parent is not { } block
        || this._memory.GetClobberingAccess(load) is not IrMemoryDef definition
        || definition.Instruction.Parent is not { } from
        || this._dominators?.Dominates(from, block) != true)
      return null;

    // Fixed storage with a known displacement has stable identity across loop iterations. Do not
    // infer equality from a repeated GEP over a loop-varying pointer or from an arbitrary far address.
    if (definition.Instruction is IrStore store && store.Value.Type.Equals(load.Type)
        && this.IsInFixedStorage(load)
        && IrAliasAnalysis.Alias(load.Pointer, load.Type, store.Pointer, store.Value.Type, this._identities)
          == IrAliasResult.MustAlias)
      return store.Value;

    if (definition.Instruction is IrCall { Callee: IrFunction { IsDeclaration: true, Name: "rt_arr_alloc" },
          ArgCount: 1 } allocation && IsInFreshAllocation(load, allocation))
      return new IrConstantInt(load.Type, 0);

    return null;
  }

  private bool IsInFixedStorage(IrLoad load) {
    if (this._identities.TryResolve(load.Pointer) is not { IsUniqueObject: true, ByteOffset: { } offset } identity
        || offset < 0 || this.StorageBounds(identity.Root) is not { } bounds)
      return false;
    var element = identity.Root switch {
      IrAlloca slot => slot.Allocated,
      IrGlobalVariable global => global.ValueType,
      _ => null,
    };
    return element is not null && element.Equals(load.Type)
      && IrAliasAnalysis.StorageBytes(element) is { } width
      && offset % width == 0 && offset / width <= bounds.Hi;
  }

  private static bool IsInFreshAllocation(IrLoad load, IrCall allocation) {
    if (allocation.GetOperand(1) is not IrConstantInt { Value: > 0 and <= ushort.MaxValue } size
        || IrAliasAnalysis.StorageBytes(load.Type) is not { } width)
      return false;
    if (ReferenceEquals(load.Pointer, allocation))
      return width <= size.Value;
    if (load.Pointer is not IrGep gep || !ReferenceEquals(gep.BasePtr, allocation)
        || gep.ByteOffset is not IrConstantInt { Value: >= 0 } index)
      return false;
    var scale = gep.ElementType is null ? 1 : IrAliasAnalysis.StorageBytes(gep.ElementType);
    // Divide first to avoid overflowing a hostile constant index.
    return scale is > 0 && size.Value >= width && index.Value <= (size.Value - width) / scale.Value;
  }
}
