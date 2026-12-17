namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Facts about explicit array storage and descriptor fields. MemorySSA, rather than a variable's
/// name or original declaration, identifies the reaching definition after DIM, REDIM or a write.
/// Unknown aliases and incompatible memory merges give no answer.
/// </summary>
public sealed class IrArrayFactAnalysis {
  private const int _MAX_MEMORY_STEPS = 128;
  private const int _MAX_MEMORY_DEPTH = 32;
  private readonly IrMemorySsa _memory;
  private readonly IrPointerIdentityAnalysis _identities;
  private readonly IrDominators? _dominators;
  private readonly IrPointerEscapeAnalysis _escape;
  private readonly IrAllocationSiteAnalysis _allocations;
  private readonly bool _enabled;
  private readonly Dictionary<IrLoad, ElementFact> _values = new(ReferenceEqualityComparer.Instance);

  private readonly record struct ElementFact(IrValue? Stored, ValueRange Range);

  internal IrArrayFactAnalysis(IrFunction function, IrMemorySsa memory,
      IrPointerIdentityAnalysis identities, IrDominators? dominators, IrPointerEscapeAnalysis escape,
      IrAllocationSiteAnalysis allocations) {
    this._memory = memory;
    this._identities = identities;
    this._dominators = dominators;
    this._escape = escape;
    this._allocations = allocations;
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
    return this.Find(load).Range;
  }

  /// <summary>Reaching same-type value, including zero from a proven fresh zeroing allocation.</summary>
  internal IrValue? StoredValue(IrLoad load) => this.Find(load).Stored;

  private ElementFact Find(IrLoad load) {
    if (!this._enabled || !load.Type.IsInteger || load.IsDeviceRead)
      return Unknown(load);
    if (this._values.TryGetValue(load, out var cached))
      return cached;
    var budget = _MAX_MEMORY_STEPS;
    var value = this._memory.AccessFor(load) is { } access
      ? this.FindAt(load, access.DefiningAccess, ref budget, _MAX_MEMORY_DEPTH) : Unknown(load);
    this._values.Add(load, value);
    return value;
  }

  private static ElementFact Unknown(IrLoad load) => new(null, ValueRange.OfType(load.Type));

  private static ElementFact Known(IrLoad load, IrValue value) => new(value,
    value is IrConstantInt constant ? ValueRange.Of(constant.Value).Fit(load.Type) : ValueRange.OfType(load.Type));

  private long? Constant(IrValue value) => value switch {
    IrConstantInt c => c.Value,
    IrLoad load when this.StoredValue(load) is IrConstantInt c => c.Value,
    _ => null,
  };

  // Walk the reaching memory versions rather than a single clobber: a phi whose incoming
  // stores disagree can still prove an interval. A cycle or exhausted budget is unknown,
  // never an optimistic partially computed union.
  private ElementFact FindAt(IrLoad load, IrMemoryAccess access, ref int budget, int depth) {
    if (--budget < 0 || depth <= 0)
      return Unknown(load);
    if (access is IrMemoryPhi phi)
      return this.JoinIncoming(load, phi, ref budget, depth - 1);
    if (access is IrMemoryUse use)
      return this.FindAt(load, use.DefiningAccess, ref budget, depth - 1);
    if (access is not IrMemoryDef definition)
      return Unknown(load);

    if (definition.Instruction is IrStore store) {
      var alias = IrAliasAnalysis.Alias(load.Pointer, load.Type, store.Pointer, store.Value.Type,
        this._identities, this._allocations);
      if (alias == IrAliasResult.NoAlias)
        return this.FindAt(load, definition.DefiningAccess, ref budget, depth - 1);
      if (alias == IrAliasResult.MustAlias && store.Value.Type.Equals(load.Type) && this.IsInFixedStorage(load)
          && (store.Value is IrConstantInt || store.Parent is { } from && load.Parent is { } block
            && this._dominators?.Dominates(from, block) == true))
        return Known(load, store.Value);
      return Unknown(load);
    }

    if (definition.Instruction is not IrCall { Callee: IrFunction { IsDeclaration: true } callee } call)
      return Unknown(load);
    if (callee.Name == "rt_arr_alloc" && call.ArgCount == 1 && IsInFreshAllocation(load, call)
        || callee.Name == "llvm.memset.p0.i32" && this.IsZeroedStorage(load, call))
      return Known(load, new IrConstantInt(load.Type, 0));

    // The array heap allocator cannot modify a private stack descriptor whose address was never
    // exposed. Keep the opaque-call barrier for arbitrary calls, shared descriptors and ERASE.
    if (callee.Name is "rt_arr_alloc" or "rt_arr_alloc_nz" or "rt_arr_alloc_ptr"
          or "rt_arr_realloc" or "rt_arr_realloc_ptr"
        && this._identities.TryResolve(load.Pointer) is { Root: IrAlloca slot }
        && this._escape.DoesNotEscape(slot))
      return this.FindAt(load, definition.DefiningAccess, ref budget, depth - 1);
    return Unknown(load);
  }

  private ElementFact JoinIncoming(IrLoad load, IrMemoryPhi phi, ref int budget, int depth) {
    var range = ValueRange.Bottom;
    foreach (var incoming in phi.Incoming) {
      var fact = this.FindAt(load, incoming.Access, ref budget, depth);
      range = range.Join(fact.Range);
      if (range == ValueRange.OfType(load.Type))
        return Unknown(load);
    }
    if (range.IsEmpty)
      return Unknown(load);
    return range.Lo == range.Hi ? Known(load, new IrConstantInt(load.Type, range.Lo)) : new(null, range);
  }

  private bool IsZeroedStorage(IrLoad load, IrCall call) {
    if (call.ArgCount != 4 || call.GetOperand(2) is not IrConstantInt { Value: 0 }
        || call.GetOperand(3) is not IrConstantInt { Value: >= 0 and <= ushort.MaxValue } size
        || call.GetOperand(4) is not IrConstantInt { Value: 0 }
        || !this.IsInFixedStorage(load)
        || this._identities.TryResolve(load.Pointer) is not { ByteOffset: { } offset } read
        || this._identities.TryResolve(call.GetOperand(1)) is not { ByteOffset: { } start } written
        || !ReferenceEquals(read.Root, written.Root)
        || IrAliasAnalysis.StorageBytes(load.Type) is not { } width
        || start < 0 || offset < start || size.Value < width)
      return false;
    return offset - start <= size.Value - width;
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
