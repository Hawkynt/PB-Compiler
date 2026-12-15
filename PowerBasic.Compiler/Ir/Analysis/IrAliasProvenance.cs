namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Additional, bounded provenance proofs for the alias oracle. Failure to establish a complete
/// proof is not evidence of aliasing or disjointness. No result is cached across IR rewrites.
/// </summary>
internal static class IrAliasProvenance {

  private const int _MAX_DEPTH = 32;
  private const int _MAX_LOCATIONS = 32;

  private readonly record struct Location(IrValue Root, long Start, long End, IrType? StorageType);

  internal static bool ProvesDisjoint(IrValue first, IrType firstType, IrValue second, IrType secondType) {
    if (IrAliasAnalysis.StorageBytes(firstType) is not { } firstBytes
        || IrAliasAnalysis.StorageBytes(secondType) is not { } secondBytes)
      return false;

    var proof = new Proof();
    var left = new List<Location>();
    var right = new List<Location>();
    if (!proof.Collect(first, 0, firstBytes, left, 0) || !proof.Collect(second, 0, secondBytes, right, 0))
      return false;

    // Type-based reasoning is permitted only for actual typed objects, not for the instruction's
    // access type in isolation. Byte blobs (including UNION storage) and differently typed views
    // never acquire a type class. Signed and unsigned interpretations share a storage class.
    if (!firstType.SameStorage(secondType)
        && left.All(location => location.StorageType?.SameStorage(firstType) == true)
        && right.All(location => location.StorageType?.SameStorage(secondType) == true))
      return true;

    foreach (var a in left)
      foreach (var b in right)
        if (ReferenceEquals(a.Root, b.Root) && a.Start < b.End && b.Start < a.End)
          return false;
    return true;
  }

  private sealed class Proof {

    private readonly HashSet<IrValue> _active = new(ReferenceEqualityComparer.Instance);
    private readonly IrPointerEscapeAnalysis _escape = new();

    public bool Collect(IrValue pointer, long offset, int width, List<Location> locations, int depth) {
      if (!pointer.Type.IsPointer || depth >= _MAX_DEPTH || locations.Count >= _MAX_LOCATIONS
          || !this._active.Add(pointer))
        return false;
      try {
        return this.CollectCore(pointer, offset, width, locations, depth);
      } catch (OverflowException) {
        return false;
      } finally {
        this._active.Remove(pointer);
      }
    }

    private bool CollectCore(IrValue pointer, long offset, int width, List<Location> locations, int depth) {
      switch (pointer) {
        case IrAlloca slot when IrAliasAnalysis.StorageBytes(slot.Allocated) is { } bytes:
          return AddLocation(slot, offset, width, (long)bytes * slot.Count, slot.Allocated, locations);

        case IrGlobalVariable global when IrAliasAnalysis.StorageBytes(global.ValueType) is { } bytes:
          var globalExtent = global.Bytes is { } blob ? blob.LongLength : (long)bytes * global.Count;
          return AddLocation(global, offset, width, globalExtent, global.Bytes is null ? global.ValueType : null, locations);

        case IrCall call when TryAllocationSize(call) is { } extent:
          return this.IsConfinedAllocation(call)
            && AddLocation(call, offset, width, extent, null, locations);

        case IrGep gep when gep.ByteOffset is IrConstantInt index:
          var displacement = gep.ElementType is null ? index.Value
            : checked(index.Value * (IrAliasAnalysis.StorageBytes(gep.ElementType) ?? 0));
          return (gep.ElementType is null || IrAliasAnalysis.StorageBytes(gep.ElementType) is not null)
            && this.Collect(gep.BasePtr, checked(offset + displacement), width, locations, depth + 1);

        case IrCast { Op: IrCastOp.BitCast } cast when cast.Value.Type == cast.Type:
          return this.Collect(cast.Value, offset, width, locations, depth + 1);

        case IrSelect select:
          return this.Collect(select.IfTrue, offset, width, locations, depth + 1)
            && this.Collect(select.IfFalse, offset, width, locations, depth + 1);

        case IrPhi phi when phi.Operands.Count > 0:
          foreach (var incoming in phi.Operands)
            if (!this.Collect(incoming, offset, width, locations, depth + 1))
              return false;
          return true;

        case IrLoad { Pointer: IrAlloca descriptor } load when FindDescriptorStore(descriptor) is { } store
            && load.Type == descriptor.Allocated:
          return this.Collect(store.Value, offset, width, locations, depth + 1);

        default:
          return false;
      }
    }

    private static bool AddLocation(IrValue root, long start, int width, long extent, IrType? type,
        List<Location> locations) {
      var end = checked(start + width);
      if (start < 0 || end > extent)
        return false;
      // Only a whole, aligned element inherits the declared storage class.
      if (type is not null && (IrAliasAnalysis.StorageBytes(type) != width || start % width != 0
          || width == 1))
        type = null;
      locations.Add(new(root, start, end, type));
      return true;
    }

    private static long? TryAllocationSize(IrCall call)
      => call.Type == IrType.FarPtr && call.ArgCount == 1
        && call.Callee is IrFunction { IsDeclaration: true, Name: "rt_arr_alloc" or "rt_arr_alloc_nz" }
        && call.GetOperand(1) is IrConstantInt { Value: > 0 and <= 0xfff0 } size
          ? size.Value : null;

    private bool IsConfinedAllocation(IrCall allocation) {
      var function = allocation.Parent?.Parent;
      if (function is null || !ReferenceEquals(allocation.Parent, function.Entry)
          || function.HasErrorHandler || function.HasInlineAsm)
        return false;

      // The DOS allocator may reuse released ranges. Until a program-point lifetime proof exists,
      // reject opaque writes, releases and explicit raw addresses anywhere in this function.
      foreach (var instruction in function.AllInstructions)
        if (instruction is IrFarPtr or IrInlineAsm
            || instruction is IrCast cast && cast.Type.IsPointer != cast.Value.Type.IsPointer
            || instruction is IrCall call && !IsFreshArrayCall(call) && IrEffects.ForCall(call).DefinesMemory)
          return false;

      return this.IsConfined(allocation, new HashSet<IrValue>(ReferenceEqualityComparer.Instance), 0);
    }

    private static bool IsFreshArrayCall(IrCall call)
      => call.Type == IrType.FarPtr && call.ArgCount == 1
        && call.Callee is IrFunction { IsDeclaration: true,
          Name: "rt_arr_alloc" or "rt_arr_alloc_nz" or "rt_arr_alloc_ptr" };

    private bool IsConfined(IrValue pointer, HashSet<IrValue> active, int depth) {
      if (depth >= _MAX_DEPTH || !active.Add(pointer))
        return false;
      try {
        if (this._escape.DoesNotEscape(pointer))
          return true;
        foreach (var user in pointer.Users) {
          switch (user) {
            case IrLoad load when ReferenceEquals(load.Pointer, pointer):
            case IrStore store when ReferenceEquals(store.Pointer, pointer) && !ReferenceEquals(store.Value, pointer):
              break;

            case IrStore { Pointer: IrAlloca descriptor } store when ReferenceEquals(store.Value, pointer)
                && ReferenceEquals(FindDescriptorStore(descriptor), store):
              foreach (var load in descriptor.Users.OfType<IrLoad>())
                if (!this.IsConfined(load, active, depth + 1))
                  return false;
              break;

            case IrGep gep when ReferenceEquals(gep.BasePtr, pointer):
            case IrCast { Op: IrCastOp.BitCast } cast when cast.Type == cast.Value.Type:
            case IrSelect:
            case IrPhi:
              if (!this.IsConfined(user, active, depth + 1))
                return false;
              break;

            default:
              return false;
          }
        }
        return true;
      } finally {
        active.Remove(pointer);
      }
    }

    private static IrStore? FindDescriptorStore(IrAlloca slot) {
      if (slot.IsSourceVariable || slot.Count != 1 || !slot.Allocated.IsPointer
          || slot.Parent?.Parent is not { } function || !ReferenceEquals(slot.Parent, function.Entry))
        return null;

      IrStore? definition = null;
      foreach (var user in slot.Users) {
        if (user is IrStore store && ReferenceEquals(store.Pointer, slot) && store.Value.Type == slot.Allocated
            && ReferenceEquals(store.Parent, function.Entry) && definition is null)
          definition = store;
        else if (user is not IrLoad load || !ReferenceEquals(load.Pointer, slot) || load.Type != slot.Allocated
                 || !ReferenceEquals(load.Parent?.Parent, function))
          return null;
      }

      if (definition is null)
        return null;
      foreach (var load in slot.Users.OfType<IrLoad>())
        if (ReferenceEquals(load.Parent, definition.Parent)
            && !definition.Parent!.Instructions.TakeWhile(i => !ReferenceEquals(i, load)).Contains(definition))
          return null;
      return definition;
    }
  }
}
