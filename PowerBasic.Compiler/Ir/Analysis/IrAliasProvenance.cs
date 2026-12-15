namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Additional, bounded provenance proofs for the alias oracle. Failure to establish a complete
/// proof is not evidence of aliasing or disjointness. No result is cached across IR rewrites.
/// </summary>
internal static partial class IrAliasProvenance {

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
    if (!proof.Collect(first, ValueRange.Of(0), firstBytes, left, 0) || !proof.Collect(second, ValueRange.Of(0), secondBytes, right, 0))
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

  private sealed partial class Proof {

    private readonly HashSet<IrValue> _active = new(ReferenceEqualityComparer.Instance);
    private readonly IrPointerEscapeAnalysis _escape = new();

    public bool Collect(IrValue pointer, ValueRange offset, int width, List<Location> locations, int depth) {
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

    private bool CollectCore(IrValue pointer, ValueRange offset, int width, List<Location> locations, int depth) {
      switch (pointer) {
        case IrAlloca slot when IrAliasAnalysis.StorageBytes(slot.Allocated) is { } bytes:
          return AddLocation(slot, offset, width, (long)bytes * slot.Count, slot.Allocated, locations);

        case IrGlobalVariable global when IrAliasAnalysis.StorageBytes(global.ValueType) is { } bytes:
          var globalExtent = global.Bytes is { } blob ? blob.LongLength : (long)bytes * global.Count;
          return AddLocation(global, offset, width, globalExtent, global.Bytes is null ? global.ValueType : null, locations);

        case IrCall call when TryAllocationSize(call) is { } extent:
          return this.IsConfinedAllocation(call)
            && AddLocation(call, offset, width, extent, null, locations);

        case IrGep gep:
          var stride = gep.ElementType is null ? 1 : IrAliasAnalysis.StorageBytes(gep.ElementType);
          if (stride is not { } elementBytes)
            return false;
          var displacement = GepIndexRange(gep.ByteOffset).Multiply(ValueRange.Of(elementBytes));
          return this.Collect(gep.BasePtr, offset.Add(displacement), width, locations, depth + 1);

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

        case IrLoad { Pointer: IrAlloca descriptor } load when load.Type == descriptor.Allocated:
          if (FindDescriptorStores(descriptor, load) is not { } stores)
            return false;
          foreach (var store in stores)
            if (!this.Collect(store.Value, offset, width, locations, depth + 1))
              return false;
          return true;

        default:
          return false;
      }
    }

    private static ValueRange RangeOf(IrValue value) => value switch {
      IrConstantInt constant => ValueRange.Of(constant.Value),
      IrCast { Op: IrCastOp.ZExt } cast when cast.Value.Type.Bits is > 0 and < 63
        => new ValueRange(0, (1L << cast.Value.Type.Bits) - 1).Fit(cast.Type),
      _ => ValueRange.OfType(value.Type),
    };

    private static ValueRange GepIndexRange(IrValue index) {
      if (!index.Type.IsInteger || index.Type.Bits <= 0)
        return ValueRange.Top;
      var range = RangeOf(index);
      // LLVM sign-extends narrow GEP indices; the C emitter uses their numeric type.
      // Refine only where both interpretations agree.
      if (index.Type.Bits < 64) {
        var limit = 1L << (index.Type.Bits - 1);
        if (range.Lo < -limit || range.Hi >= limit)
          return ValueRange.Top;
      }
      return range;
    }

    private static bool AddLocation(IrValue root, ValueRange offset, int width, long extent, IrType? type,
        List<Location> locations) {
      if (offset.IsEmpty || offset.IsTop || offset.Lo < 0)
        return false;
      var end = checked(offset.Hi + width);
      if (end > extent)
        return false;
      // Only a whole, aligned element inherits the declared storage class. A range of
      // starts is not proof of alignment, even when its endpoints are aligned.
      if (type is not null && (IrAliasAnalysis.StorageBytes(type) != width || offset.Lo != offset.Hi
          || offset.Lo % width != 0 || width == 1))
        type = null;
      locations.Add(new(root, offset.Lo, end, type));
      return true;
    }

    private static long? TryAllocationSize(IrCall call) {
      if (IsInitialAllocation(call))
        return MinimumExtent(call, 1, call.Callee.Name == "rt_arr_alloc_ptr");
      if (IsValidatedLifetimeCall(call) && call.Type == IrType.FarPtr)
        return MinimumExtent(call, 3, call.Callee.Name == "rt_arr_realloc_ptr");
      return null;
    }

    // Range solving reads array facts, which query alias analysis, which lands here again.
    // While a range analysis built for an extent is solving or queried, nested queries use only the
    // context-free range: weaker, so still sound, and the recursion stays one level deep.
    [ThreadStatic] private static bool _solvingExtentRanges;

    private static long? MinimumExtent(IrCall call, int operand, bool pointerCount) {
      var count = call.GetOperand(operand);
      if (count.Type != IrType.I32)
        return null;
      var range = RangeOf(count);
      if (count is not IrConstantInt && !_solvingExtentRanges && call.Parent?.Parent is { } function) {
        _solvingExtentRanges = true;
        try {
          if (IrRangeAnalysis.Build(function) is { } ranges)
            range = ranges.RangeAt(count, call.Parent!);
        } finally {
          _solvingExtentRanges = false;
        }
      }
      // The narrowest supported pointer is two bytes. A wider target may allocate
      // more, but never less. Reject sizes exceeding the DOS heap's representable span.
      var stride = pointerCount ? 2 : 1;
      return !range.IsEmpty && range.Lo > 0 && range.Hi <= 0xfff0 / stride
        ? range.Lo * stride : null;
    }

    private static bool IsInitialAllocation(IrCall call)
      => call.Type == IrType.FarPtr && call.ArgCount == 1
        && call.Callee is IrFunction { IsDeclaration: true,
          Name: "rt_arr_alloc" or "rt_arr_alloc_nz" or "rt_arr_alloc_ptr" };

    private static bool IsValidatedLifetimeCall(IrCall call) {
      if (call.Callee is not IrFunction { IsDeclaration: true } callee)
        return false;
      var isReallocation = callee.Name is "rt_arr_realloc" or "rt_arr_realloc_ptr";
      if (!isReallocation && callee.Name is not ("rt_arr_free" or "rt_arr_free_ptr"))
        return false;
      if (call.ArgCount != (isReallocation ? 3 : 2)
          || call.Type != (isReallocation ? IrType.FarPtr : IrType.Void)
          || call.GetOperand(1) is not IrCall old || !IsInitialAllocation(old)
          || !ReferenceEquals(old.Parent?.Parent, call.Parent?.Parent)
          || old.Parent is null || call.Parent is null)
        return false;
      var pointerCount = old.Callee.Name == "rt_arr_alloc_ptr";
      if (pointerCount != (callee.Name is "rt_arr_free_ptr" or "rt_arr_realloc_ptr")
          || MinimumExtent(old, 1, pointerCount) is null)
        return false;
      var originalSize = old.GetOperand(1);
      var releasedSize = call.GetOperand(2);
      if (!ReferenceEquals(originalSize, releasedSize)
          && !(originalSize is IrConstantInt a && releasedSize is IrConstantInt b
               && a.Type == b.Type && a.Value == b.Value))
        return false;

      // A repeated free or a free in a loop could roll the DOS bump pointer back
      // into a subsequently allocated block. Do not accept such a lifetime contract.
      return IsSingleExecution(old.Parent) && IsSingleExecution(call.Parent)
        && old.Users.OfType<IrCall>().Count(user => user.Callee is IrFunction {
          Name: "rt_arr_free" or "rt_arr_free_ptr" or "rt_arr_realloc" or "rt_arr_realloc_ptr",
        }) == 1;
    }

    private bool IsConfinedAllocation(IrCall allocation) {
      var function = allocation.Parent?.Parent;
      if (function is null || allocation.Parent is not { } block || !IsSingleExecution(block)
          || function.HasErrorHandler || function.HasInlineAsm)
        return false;

      // Lifetime-ending calls are allowed only with a validated direct old object;
      // the use-graph proof below still rejects the particular root they retire.
      foreach (var instruction in function.AllInstructions)
        if (IsRawAddressOperation(instruction)
            || instruction is IrCall call && !IsInitialAllocation(call)
              && !IsValidatedLifetimeCall(call) && !IsTerminalError(call)
              && IrEffects.ForCall(call).DefinesMemory)
          return false;

      return this.IsConfined(allocation, new HashSet<IrValue>(ReferenceEqualityComparer.Instance), 0);
    }

    private static bool IsRawAddressOperation(IrInstruction instruction)
      => instruction is IrFarPtr or IrInlineAsm
        || instruction is IrCast cast && (cast.Type.IsPointer || cast.Value.Type.IsPointer)
          && cast.Type != cast.Value.Type;

    private static bool IsTerminalError(IrCall call)
      => call.Callee is IrFunction { IsDeclaration: true, Name: "rt_error" }
        && call.Parent?.Terminator is IrUnreachable;

    private static bool IsSingleExecution(IrBasicBlock block) {
      var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
      var work = new Queue<IrBasicBlock>(block.Successors);
      while (work.TryDequeue(out var next)) {
        if (ReferenceEquals(next, block) || seen.Count >= 256)
          return false;
        if (!seen.Add(next))
          continue;
        foreach (var successor in next.Successors)
          work.Enqueue(successor);
      }
      return true;
    }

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
                && IsPrivateDescriptor(descriptor):
              foreach (var load in descriptor.Users.OfType<IrLoad>())
                if ((FindDescriptorStores(descriptor, load) is not { } reaching || reaching.Contains(store))
                    && !this.IsConfined(load, active, depth + 1))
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

    private static bool IsPrivateDescriptor(IrAlloca slot, bool isHandleSlot = false) {
      if ((!isHandleSlot && slot.IsSourceVariable) || slot.EnvRole != ClosureEnvRole.None || slot.Count != 1
          || (!slot.Allocated.IsPointer && !(isHandleSlot && slot.Allocated == IrType.I16)) || slot.Parent?.Parent is not { } function
          || !ReferenceEquals(slot.Parent, function.Entry) || function.HasErrorHandler || function.HasInlineAsm
          || function.AllInstructions.Any(IsRawAddressOperation))
        return false;

      foreach (var user in slot.Users)
        if (user is IrStore store && ReferenceEquals(store.Pointer, slot)
            && !ReferenceEquals(store.Value, slot) && store.Value.Type == slot.Allocated
            && ReferenceEquals(store.Parent?.Parent, function))
          continue;
        else if (user is not IrLoad load || !ReferenceEquals(load.Pointer, slot)
                 || load.Type != slot.Allocated || !ReferenceEquals(load.Parent?.Parent, function))
          return false;
      return true;
    }

    private static IReadOnlyList<IrStore>? FindDescriptorStores(IrAlloca slot, IrLoad load, bool isHandleSlot = false) {
      if (!IsPrivateDescriptor(slot, isHandleSlot) || load.Parent is not { } block)
        return null;
      var index = 0;
      while (index < block.Instructions.Count && !ReferenceEquals(block.Instructions[index], load))
        ++index;
      if (index == block.Instructions.Count)
        return null;

      // Walk backwards to the first definition on every incoming path. The initial
      // prefix is distinct from a full block reached via a loop backedge.
      if (LastStore(slot, block, index) is { } local)
        return [local];
      var results = new List<IrStore>();
      var seen = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
      var work = new Queue<IrBasicBlock>(block.Predecessors);
      if (work.Count == 0)
        return null;
      while (work.TryDequeue(out var predecessor)) {
        if (!seen.Add(predecessor))
          continue;
        if (seen.Count > 256 || results.Count >= _MAX_LOCATIONS)
          return null;
        if (LastStore(slot, predecessor, predecessor.Instructions.Count) is { } definition) {
          if (!results.Contains(definition))
            results.Add(definition);
          continue;
        }
        var incoming = predecessor.Predecessors.ToArray();
        if (incoming.Length == 0)
          return null; // uninitialized on at least one path
        foreach (var previous in incoming)
          work.Enqueue(previous);
      }
      return results.Count == 0 ? null : results;
    }

    private static IrStore? LastStore(IrAlloca slot, IrBasicBlock block, int before) {
      for (var index = before - 1; index >= 0; --index)
        if (block.Instructions[index] is IrStore store && ReferenceEquals(store.Pointer, slot))
          return store;
      return null;
    }
  }
}
