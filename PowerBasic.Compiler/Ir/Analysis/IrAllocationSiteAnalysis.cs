namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Function-local provenance of live runtime allocations. A site represents an abstract object,
/// not an address or a unique dynamic instance. Distinct live sites can prove disjointness;
/// equal sites cannot establish must-alias. String handles are not raw memory addresses on DOS.
/// </summary>
public sealed class IrAllocationSiteAnalysis {

  private const int _MAX_STEPS = 256;
  private const int _MAX_DEPTH = 48;
  private readonly IrFunction _function;
  private readonly IrMemorySsa _memory;
  private readonly IrPointerIdentityAnalysis _identities;
  private readonly IrPointerEscapeAnalysis _escape;
  private readonly Dictionary<IrValue, Origin?> _origins = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrCall, bool> _live = new(ReferenceEqualityComparer.Instance);

  // Offset and extent use bytes for numeric arrays, pointer elements for string arrays,
  // and a nonempty length witness for opaque string handles.
  private readonly record struct Origin(IrCall Site, long? Offset, long Extent, bool IsPointerArray);

  internal IrAllocationSiteAnalysis(IrFunction function, IrMemorySsa memory,
      IrPointerIdentityAnalysis identities, IrPointerEscapeAnalysis escape) {
    this._function = function;
    this._memory = memory;
    this._identities = identities;
    this._escape = escape;
  }

  /// <summary>True only for two proven distinct, live objects; false is not a must-alias result.</summary>
  public bool AreDistinctObjects(IrValue first, IrValue second) {
    ArgumentNullException.ThrowIfNull(first);
    ArgumentNullException.ThrowIfNull(second);
    return this.Resolve(first) is { } a && this.Resolve(second) is { } b && this.AreDistinct(a, b);
  }

  /// <summary>Proves two raw array accesses disjoint, including their complete access widths.</summary>
  public bool AreDisjointAccesses(IrValue first, IrType firstType, IrValue second, IrType secondType) {
    ArgumentNullException.ThrowIfNull(first);
    ArgumentNullException.ThrowIfNull(firstType);
    ArgumentNullException.ThrowIfNull(second);
    ArgumentNullException.ThrowIfNull(secondType);
    return first.Type.IsFarPointer && second.Type.IsFarPointer
      && this.Resolve(first) is { } a && this.Resolve(second) is { } b
      && IsWithin(a, firstType) && IsWithin(b, secondType) && this.AreDistinct(a, b);
  }

  private bool AreDistinct(Origin first, Origin second)
    => !ReferenceEquals(first.Site, second.Site)
       && this.IsLive(first.Site, _MAX_DEPTH) && this.IsLive(second.Site, _MAX_DEPTH);

  private static bool IsWithin(Origin origin, IrType accessType) {
    if (origin.Offset is not { } offset || offset < 0)
      return false;
    var width = origin.IsPointerArray
      ? accessType.IsPointer ? 1 : (int?)null
      : IrAliasAnalysis.StorageBytes(accessType);
    return width is > 0 && width.Value <= origin.Extent && offset <= origin.Extent - width.Value;
  }

  private Origin? Resolve(IrValue value) {
    if (this._function.HasInlineAsm || this._function.HasErrorHandler)
      return null;
    if (this._origins.TryGetValue(value, out var cached))
      return cached;
    var budget = _MAX_STEPS;
    var origin = this.Resolve(value, ref budget, _MAX_DEPTH);
    this._origins[value] = origin;
    return origin;
  }

  private Origin? Resolve(IrValue value, ref int budget, int depth) {
    if (--budget < 0 || depth <= 0 || !value.Type.IsPointer
        || value is not IrInstruction instruction
        || !ReferenceEquals(instruction.Parent?.Parent, this._function))
      return null;
    switch (value) {
      case IrCall call:
        return this.ResolveCall(call, ref budget, depth - 1);
      case IrCast { Op: IrCastOp.BitCast } cast when cast.Value.Type.Equals(cast.Type):
        return this.Resolve(cast.Value, ref budget, depth - 1);
      case IrGep gep when gep.Type.IsFarPointer:
        return this.ResolveGep(gep, ref budget, depth - 1);
      case IrSelect select:
        return Merge(this.Resolve(select.IfTrue, ref budget, depth - 1),
          this.Resolve(select.IfFalse, ref budget, depth - 1));
      case IrPhi phi when phi.Operands.Count > 0:
        var joined = this.Resolve(phi.GetOperand(0), ref budget, depth - 1);
        for (var i = 1; i < phi.Operands.Count && joined is not null; ++i)
          joined = Merge(joined, this.Resolve(phi.GetOperand(i), ref budget, depth - 1));
        return joined;
      case IrLoad load when !load.IsDeviceRead && this.IsDescriptor(load.Pointer, load.Type)
                           && this._memory.AccessFor(load) is { } access:
        return this.Reaching(load, access.DefiningAccess, ref budget, depth - 1);
      default:
        return null;
    }
  }

  private Origin? ResolveCall(IrCall call, ref int budget, int depth) {
    if (!IsRuntimeOperation(call))
      return null;
    var name = RuntimeName(call);
    if (call.Type.IsFarPointer) {
      var index = name switch {
        "rt_arr_alloc" or "rt_arr_alloc_nz" or "rt_arr_alloc_ptr" when call.ArgCount == 1 => 1,
        "rt_arr_realloc" or "rt_arr_realloc_ptr" when call.ArgCount == 3 => 3,
        _ => 0,
      };
      var pointerArray = name is "rt_arr_alloc_ptr" or "rt_arr_realloc_ptr";
      // DOS accepts at most FFF0 bytes; pointer arrays scale a count by two there.
      var max = pointerArray ? 0x7FF8 : 0xFFF0;
      return index != 0 && call.GetOperand(index) is IrConstantInt { Value: > 0 } size
        && size.Value <= max ? new(call, 0, size.Value, pointerArray) : null;
    }
    if (!call.Type.Equals(IrType.Ptr))
      return null;
    var length = name switch {
      "rt_str_chr" when call.ArgCount == 1 => 1L,
      "rt_str_const" or "rt_str_from_fixed" when call.ArgCount == 2 => PositiveStringLength(call.GetOperand(2)),
      "rt_str_space" when call.ArgCount == 1 => PositiveStringLength(call.GetOperand(1)),
      "rt_str_string" when call.ArgCount == 2 => PositiveStringLength(call.GetOperand(1)),
      "rt_str_dup" when call.ArgCount == 1 => this.Resolve(call.GetOperand(1), ref budget, depth)?.Extent,
      _ => null,
    };
    return length is > 0 ? new(call, 0, length.Value, false) : null;
  }

  private static long? PositiveStringLength(IrValue value)
    => value is IrConstantInt { Value: > 0 and <= short.MaxValue } count ? count.Value : null;

  private Origin? ResolveGep(IrGep gep, ref int budget, int depth) {
    if (this.Resolve(gep.BasePtr, ref budget, depth) is not { } origin)
      return null;
    if (origin.Offset is not { } start || gep.ByteOffset is not IrConstantInt index
        || !IsUnambiguousIndex(index))
      return origin with { Offset = null };
    var scale = origin.IsPointerArray
      ? gep.ElementType is { IsPointer: true } ? 1 : (int?)null
      : gep.ElementType is null ? 1 : IrAliasAnalysis.StorageBytes(gep.ElementType);
    if (gep.ElementType is null && index.Value == 0)
      return origin;
    if (scale is not { } stride)
      return origin with { Offset = null };
    try {
      var offset = checked(start + index.Value * stride);
      // Do not recover a bound after an intermediate address left the allocation.
      return origin with { Offset = offset >= 0 && offset <= origin.Extent ? offset : null };
    } catch (OverflowException) {
      return origin with { Offset = null };
    }
  }

  private static bool IsUnambiguousIndex(IrConstantInt index) {
    var bits = index.Type.Bits;
    if (!index.Type.IsInteger || bits <= 0)
      return false;
    if (bits >= 64)
      return true;
    var limit = 1L << (bits - 1);
    return index.Value >= -limit && index.Value < limit;
  }

  private static Origin? Merge(Origin? first, Origin? second)
    => first is { } a && second is { } b && ReferenceEquals(a.Site, b.Site)
      ? a with { Offset = a.Offset == b.Offset ? a.Offset : null } : null;

  private bool IsDescriptor(IrValue pointer, IrType type)
    => pointer is IrAlloca { Count: 1 } slot && type.IsPointer && slot.Allocated.Equals(type)
       && ReferenceEquals(slot.Parent?.Parent, this._function) && this._escape.DoesNotEscape(slot)
       && slot.Users.All(user => user switch {
         IrLoad load => ReferenceEquals(load.Pointer, slot) && load.Type.Equals(type),
         IrStore store => ReferenceEquals(store.Pointer, slot) && store.Value.Type.Equals(type),
         _ => false,
       });

  private Origin? Reaching(IrLoad load, IrMemoryAccess access, ref int budget, int depth) {
    if (--budget < 0 || depth <= 0)
      return null;
    if (access is IrMemoryPhi phi) {
      if (phi.Incoming.Count == 0)
        return null;
      var joined = this.Reaching(load, phi.Incoming[0].Access, ref budget, depth - 1);
      foreach (var incoming in phi.Incoming.Skip(1)) {
        if (joined is null)
          break;
        joined = Merge(joined, this.Reaching(load, incoming.Access, ref budget, depth - 1));
      }
      return joined;
    }
    if (access is not IrMemoryInstructionAccess prior)
      return null;
    if (prior.Instruction is IrStore store) {
      if (ReferenceEquals(store.Pointer, load.Pointer))
        return this.Resolve(store.Value, ref budget, depth - 1);
      if (IrAliasAnalysis.MayAlias(load.Pointer, load.Type, store.Pointer, store.Value.Type, this._identities)
          && !store.Pointer.Type.IsFarPointer)
        return null;
    } else if (prior is IrMemoryDef && (prior.Instruction is not IrCall call || !IsRuntimeOperation(call)))
      return null;
    // The modeled runtime operations never rewrite private descriptor cells. Far-array data
    // stores are not writes to the near stack cell holding the handle.
    return this.Reaching(load, prior.DefiningAccess, ref budget, depth - 1);
  }

  private static string? RuntimeName(IrCall call)
    => call.Callee is IrFunction { IsDeclaration: true } callee ? callee.Name : null;

  private static bool IsRuntimeOperation(IrCall call) => RuntimeName(call) switch {
    "rt_arr_alloc" or "rt_arr_alloc_nz" or "rt_arr_alloc_ptr"
      => HasSignature(call, IrType.FarPtr, IrType.I32),
    "rt_arr_realloc" or "rt_arr_realloc_ptr"
      => HasSignature(call, IrType.FarPtr, IrType.FarPtr, IrType.I32, IrType.I32),
    "rt_arr_free" or "rt_arr_free_ptr" => HasSignature(call, IrType.Void, IrType.FarPtr, IrType.I32),
    "rt_str_chr" or "rt_str_space" => HasSignature(call, IrType.Ptr, IrType.I32),
    "rt_str_dup" => HasSignature(call, IrType.Ptr, IrType.Ptr),
    "rt_str_free" or "rt_print_strvar" => HasSignature(call, IrType.Void, IrType.Ptr),
    "rt_str_len_borrow" or "rt_str_len" => HasSignature(call, IrType.I32, IrType.Ptr),
    "rt_str_const" or "rt_str_from_fixed" => HasSignature(call, IrType.Ptr, IrType.Ptr, IrType.I32),
    "rt_str_string" => HasSignature(call, IrType.Ptr, IrType.I32, IrType.I32),
    "rt_str_char_at_borrow" => HasSignature(call, IrType.I32, IrType.Ptr, IrType.I32),
    "rt_error" or "rt_print_i32" => HasSignature(call, IrType.Void, IrType.I32),
    "rt_print_i16" => HasSignature(call, IrType.Void, IrType.I16),
    "rt_print_nl" or "rt_print_comma" => HasSignature(call, IrType.Void),
    "rt_print_str" => HasSignature(call, IrType.Void, IrType.Ptr, IrType.I32),
    _ => IrEffects.ForCall(call).IsEffectFree && !call.Type.IsPointer
      && call.Args.All(argument => !argument.Type.IsPointer),
  };

  private static bool HasSignature(IrCall call, IrType result, params IrType[] arguments)
    => call.Callee is IrFunction callee && call.Type.Equals(result) && callee.ReturnType.Equals(result)
       && call.ArgCount == arguments.Length && !callee.IsVarArgs
       && arguments.SequenceEqual(call.Args.Select(argument => argument.Type))
       && arguments.SequenceEqual(callee.Parameters.Select(parameter => parameter.Type));

  private bool IsLive(IrCall site, int depth) {
    if (depth <= 0)
      return false;
    if (this._live.TryGetValue(site, out var cached))
      return cached;
    // DUP is fresh only for a known nonempty, still-live source.
    if (RuntimeName(site) == "rt_str_dup"
        && (this.Resolve(site.GetOperand(1)) is not { } source || !this.IsLive(source.Site, depth - 1)))
      return this._live[site] = false;
    foreach (var instruction in this._function.AllInstructions)
      if (this.Invalidates(instruction, site))
        return this._live[site] = false;
    return this._live[site] = true;
  }

  private bool Invalidates(IrInstruction instruction, IrCall site) {
    switch (instruction) {
      case IrInlineAsm or IrFarPtr:
      case IrCast { Op: IrCastOp.IntToPtr or IrCastOp.PtrToInt }:
        return true;
      case IrCast cast when cast.Value.Type.IsPointer && !cast.Value.Type.Equals(cast.Type):
        return true;
      case IrCall call:
        if (!IsRuntimeOperation(call))
          return true;
        return RuntimeName(call) switch {
          "rt_arr_free" or "rt_arr_free_ptr" or "rt_arr_realloc" or "rt_arr_realloc_ptr"
            => site.Type.IsFarPointer && this.ArrayReleaseMayInvalidate(call, site),
          "rt_str_free" or "rt_str_len" or "rt_print_strvar"
            => !site.Type.IsFarPointer && this.MayDenote(call.GetOperand(1), site),
          _ => false,
        };
      case IrStore { IsPackedMode13Write: true }:
        return true;
      case IrStore store:
        // Arbitrary pointer writes can change descriptor cells or allocator state. Ordinary
        // storage objects and derived array pointers have an identified storage origin.
        if (this._identities.TryResolve(store.Pointer) is not { IsUniqueObject: true }
            && (!store.Pointer.Type.IsFarPointer || this.Resolve(store.Pointer) is null))
          return true;
        return store.Value.Type.IsPointer && !this.IsDescriptor(store.Pointer, store.Value.Type)
          && this.MayDenote(store.Value, site);
      case IrRet { Value: { } value }:
        return this.MayDenote(value, site);
      default:
        return false;
    }
  }

  private bool ArrayReleaseMayInvalidate(IrCall release, IrCall site) {
    if (this.Resolve(release.GetOperand(1)) is not { Offset: 0 } old)
      return true;
    var pointerArray = RuntimeName(release) is "rt_arr_free_ptr" or "rt_arr_realloc_ptr";
    return old.IsPointerArray != pointerArray
      || release.GetOperand(2) is not IrConstantInt count || count.Value != old.Extent
      || ReferenceEquals(old.Site, site);
  }

  private bool MayDenote(IrValue value, IrCall site) {
    if (!value.Type.Equals(site.Type) || value is IrAlloca or IrGlobalVariable
        || value is IrNullPtr && !site.Type.IsFarPointer)
      return false;
    return this.Resolve(value) is not { } origin || ReferenceEquals(origin.Site, site);
  }
}
