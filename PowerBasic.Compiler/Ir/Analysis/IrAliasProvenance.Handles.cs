namespace PowerBasic.Compiler.Ir.Analysis;

internal static partial class IrAliasProvenance {

  internal static bool ProvesDistinctHandles(IrValue first, IrValue second, IrAllocationHandleKind kind) {
    var proof = new Proof();
    var left = new HashSet<IrCall>(ReferenceEqualityComparer.Instance);
    var right = new HashSet<IrCall>(ReferenceEqualityComparer.Instance);
    return proof.CollectHandles(first, kind, left, 0)
      && proof.CollectHandles(second, kind, right, 0)
      && !left.Overlaps(right);
  }

  private sealed partial class Proof {

    public bool CollectHandles(IrValue value, IrAllocationHandleKind kind, HashSet<IrCall> roots, int depth) {
      var expectedType = kind == IrAllocationHandleKind.String ? IrType.Ptr : IrType.I16;
      if (value.Type != expectedType || depth >= _MAX_DEPTH || roots.Count >= _MAX_LOCATIONS
          || !this._active.Add(value))
        return false;
      try {
        return this.CollectHandleCore(value, kind, roots, depth);
      } finally {
        this._active.Remove(value);
      }
    }

    private bool CollectHandleCore(IrValue value, IrAllocationHandleKind kind, HashSet<IrCall> roots, int depth) {
      switch (value) {
        case IrCall call:
          if (!this.IsLiveHandleAllocation(call, kind, depth))
            return false;
          roots.Add(call);
          return true;

        case IrSelect select:
          return this.CollectHandles(select.IfTrue, kind, roots, depth + 1)
            && this.CollectHandles(select.IfFalse, kind, roots, depth + 1);

        case IrPhi phi when phi.Operands.Count > 0:
          foreach (var incoming in phi.Operands)
            if (!this.CollectHandles(incoming, kind, roots, depth + 1))
              return false;
          return true;

        case IrLoad { Pointer: IrAlloca slot } load when load.Type == slot.Allocated:
          if (FindDescriptorStores(slot, load, isHandleSlot: true) is not { } stores)
            return false;
          foreach (var store in stores)
            if (!this.CollectHandles(store.Value, kind, roots, depth + 1))
              return false;
          return true;

        case IrCast { Op: IrCastOp.BitCast } cast when cast.Type == cast.Value.Type:
          return this.CollectHandles(cast.Value, kind, roots, depth + 1);

        default:
          return false;
      }
    }

    private bool IsLiveHandleAllocation(IrCall call, IrAllocationHandleKind kind, int depth) {
      if (call.Callee is not IrFunction { IsDeclaration: true } callee
          || call.Parent is not { Parent: { } function } block
          || !IsSingleExecution(block) || function.HasErrorHandler || function.HasInlineAsm
          || !IsNonemptyProducer(call, callee.Name, kind, depth))
        return false;

      // Compaction can move string bytes but preserves live handle identities. Unknown
      // operations, raw addressing and any unmodeled release defeat this context-free proof.
      foreach (var instruction in function.AllInstructions)
        if (IsRawAddressOperation(instruction)
            || instruction is IrCall other && !IsKnownHandleOperation(other)
              && !IsTerminalError(other) && IrEffects.ForCall(other).DefinesMemory)
          return false;

      return this.IsConfinedHandle(call, kind, new(ReferenceEqualityComparer.Instance), 0);
    }

    private bool IsNonemptyProducer(IrCall call, string name, IrAllocationHandleKind kind, int depth) {
      return (kind, name) switch {
        (IrAllocationHandleKind.String, "rt_str_const") when call.ArgCount == 2
          && call.GetOperand(1).Type == IrType.Ptr => PositiveSize(call.GetOperand(2), 32750),
        (IrAllocationHandleKind.String, "rt_str_dup") when call.ArgCount == 1
          => this.CollectHandles(call.GetOperand(1), kind, new(ReferenceEqualityComparer.Instance), depth + 1),
        (IrAllocationHandleKind.Huge, "rt_huge_alloc") when call.ArgCount == 1
          => PositiveSize(call.GetOperand(1), 0xffff0),
        (IrAllocationHandleKind.Ems, "rt_ems_alloc") when call.ArgCount == 1
          => PositiveSize(call.GetOperand(1), 0x3fff0000),
        _ => false,
      };
    }

    private static bool PositiveSize(IrValue value, long maximum)
      => value is IrConstantInt { Value: > 0 } constant && constant.Type == IrType.I32
        && constant.Value <= maximum;

    private static bool IsKnownHandleOperation(IrCall call)
      => call.Callee is IrFunction { IsDeclaration: true } callee && callee.Name switch {
        "rt_str_const" => call.Type == IrType.Ptr && call.ArgCount == 2,
        "rt_str_dup" => call.Type == IrType.Ptr && call.ArgCount == 1,
        "rt_huge_alloc" or "rt_ems_alloc" => call.Type == IrType.I16 && call.ArgCount == 1,
        "rt_huge_zero" or "rt_ems_zero" or "rt_ems_map2" => call.Type.IsVoid && call.ArgCount == 2,
        "rt_ems_frame" => call.Type == IrType.I16 && call.ArgCount == 0,
        _ => false,
      };

    private bool IsConfinedHandle(IrValue handle, IrAllocationHandleKind kind, HashSet<IrValue> active, int depth) {
      if (depth >= _MAX_DEPTH || !active.Add(handle))
        return false;
      try {
        foreach (var user in handle.Users) {
          switch (user) {
            case IrStore { Pointer: IrAlloca slot } store when ReferenceEquals(store.Value, handle)
                && IsPrivateDescriptor(slot, isHandleSlot: true):
              foreach (var load in slot.Users.OfType<IrLoad>())
                if ((FindDescriptorStores(slot, load, isHandleSlot: true) is not { } reaching
                    || reaching.Contains(store)) && !this.IsConfinedHandle(load, kind, active, depth + 1))
                  return false;
              break;

            case IrSelect:
            case IrPhi:
            case IrCast { Op: IrCastOp.BitCast } cast when cast.Type == cast.Value.Type:
              if (user.Type != handle.Type || !this.IsConfinedHandle(user, kind, active, depth + 1))
                return false;
              break;

            case IrCmp:
              break;

            case IrCall call when BorrowsHandle(call, handle, kind):
              break;

            default:
              return false;
          }
        }
        return true;
      } finally {
        active.Remove(handle);
      }
    }

    private static bool BorrowsHandle(IrCall call, IrValue handle, IrAllocationHandleKind kind) {
      if (call.Callee is not IrFunction { IsDeclaration: true } callee || call.ArgCount == 0
          || !ReferenceEquals(call.GetOperand(1), handle))
        return false;
      return (kind, callee.Name) switch {
        (IrAllocationHandleKind.String, "rt_str_dup") => call.ArgCount == 1 && call.Type == IrType.Ptr,
        (IrAllocationHandleKind.String, "rt_str_len_borrow" or "rt_str_char_at_borrow")
          => !IrEffects.ForCall(call).DefinesMemory,
        (IrAllocationHandleKind.Huge, "rt_huge_zero") => IsKnownHandleOperation(call),
        (IrAllocationHandleKind.Ems, "rt_ems_zero" or "rt_ems_map2") => IsKnownHandleOperation(call),
        _ => false,
      };
    }
  }
}
