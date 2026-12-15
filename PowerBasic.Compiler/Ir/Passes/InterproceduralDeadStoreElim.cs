using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>O0162: remove a store whose incoming bytes cannot survive a subsequent direct call.</summary>
public static class InterproceduralDeadStoreElim {

  private const int _PROOF_BUDGET = 512;

  private enum Observation { Clear, Killed, Unknown }

  private readonly record struct Location(IrValue Root, long Start, long End);

  /// <summary>Remove proven dead stores without removing the instructions that evaluated their operands.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var removed = 0;
    var identities = new IrPointerIdentityAnalysis();
    foreach (var function in module.Functions) {
      if (!CanInspect(function) || !function.AllInstructions.Any(instruction => instruction is IrCall))
        continue;
      foreach (var block in function.Blocks) {
        foreach (var store in block.Instructions.OfType<IrStore>().ToArray()) {
          if (store.IsPackedMode13Write
              || TryLocation(identities.TryResolve(store.Pointer), store.Value.Type) is not { } target
              || !IsOwnedRange(module, target))
            continue;
          var proof = new Proof(module, identities, target, function);
          if (!proof.IsDead(store, block))
            continue;
          store.EraseFromParent();
          ++removed;
        }
      }
    }
    return removed;
  }

  private static bool CanInspect(IrFunction function)
    => !function.IsDeclaration && !function.HasErrorHandler && !function.HasInlineAsm;

  private static Location? TryLocation(IrPointerIdentity? identity, IrType type) {
    if (identity is not { IsUniqueObject: true, ByteOffset: { } start } known
        || start < 0 || IrAliasAnalysis.StorageBytes(type) is not { } bytes
        || start > long.MaxValue - bytes)
      return null;
    return new(known.Root, start, start + bytes);
  }

  private static bool IsOwnedRange(IrModule module, Location location) {
    var (type, count) = location.Root switch {
      IrAlloca slot => (slot.Allocated, slot.Count),
      IrGlobalVariable global when module.Globals.Contains(global) && !global.HasConstantInitializer
          && !global.Name.StartsWith("rt_", StringComparison.Ordinal) => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    return count > 0 && IrAliasAnalysis.StorageBytes(type) is { } bytes
      && location.End <= (long)count * bytes;
  }

  private sealed class Proof(
      IrModule module, IrPointerIdentityAnalysis identities, Location target, IrFunction caller) {
    private readonly HashSet<IrFunction> _active = new(ReferenceEqualityComparer.Instance) { caller };
    private int _remaining = _PROOF_BUDGET;

    private bool _sawCall;

    public bool IsDead(IrStore candidate, IrBasicBlock block) {
      // Re-entering the candidate block cannot prove deadness: the very store we would remove
      // must not serve as its own killing write on the next loop iteration.
      var summaries = new Dictionary<IrBasicBlock, Observation>(ReferenceEqualityComparer.Instance) {
        [block] = Observation.Unknown,
      };
      var result = this.SummarizeInstructions(
        block.Instructions.SkipWhile(i => !ReferenceEquals(i, candidate)).Skip(1), null, candidate);
      if (result == Observation.Clear)
        result = this.SummarizeSuccessors(block, null, summaries, candidate);
      return result == Observation.Killed && this._sawCall;
    }

    private Observation SummarizeInstructions(IEnumerable<IrInstruction> instructions,
        Dictionary<IrArgument, IrPointerIdentity?>? bindings, IrStore? candidate) {
      foreach (var instruction in instructions) {
        if (candidate is not null && instruction is IrCall call) {
          this._sawCall = true;
          if (this.IsIgnoredTemporary(candidate, call))
            return Observation.Killed;
        }
        var result = this.Inspect(instruction, bindings);
        if (result != Observation.Clear)
          return result;
      }
      return Observation.Clear;
    }

    // Only a compiler-private scalar whose sole address uses are its initialization and this
    // call can die merely because the corresponding formal is unused, without a later overwrite.
    private bool IsIgnoredTemporary(IrStore candidate, IrCall call) {
      if (candidate.Pointer is not IrAlloca { IsSourceVariable: false } slot
          || !ReferenceEquals(target.Root, slot)
          || slot.Users.Any(user => !ReferenceEquals(user, candidate) && !ReferenceEquals(user, call))
          || call.Callee is not IrFunction callee || callee.NoInline || !this.CanEnter(call, callee))
        return false;
      var found = false;
      for (var index = 0; index < call.ArgCount; ++index) {
        if (!ReferenceEquals(call.GetOperand(index + 1), slot))
          continue;
        if (!callee.Parameters[index].HasNoUsers)
          return false;
        found = true;
      }
      return found;
    }

    private bool CanEnter(IrCall call, IrFunction callee)
      => CanInspect(callee) && module.Functions.Contains(callee) && !callee.IsVarArgs
        && call.ArgCount == callee.Parameters.Count && Equals(call.Type, callee.ReturnType)
        && callee.Parameters.Select((parameter, index) => Equals(parameter.Type, call.GetOperand(index + 1).Type))
          .All(matches => matches)
        && !this._active.Contains(callee);

    private Observation Inspect(IrInstruction instruction, Dictionary<IrArgument, IrPointerIdentity?>? bindings) {
      if (--this._remaining < 0)
        return Observation.Unknown;
      switch (instruction) {
        case IrLoad { IsDeviceRead: false } load:
          var read = TryLocation(this.Resolve(load.Pointer, bindings), load.Type);
          return read is { } access && IsOwnedRange(module, access) && (!ReferenceEquals(access.Root, target.Root)
            || access.End <= target.Start || access.Start >= target.End)
            ? Observation.Clear : Observation.Unknown;
        case IrStore { IsPackedMode13Write: false } store:
          if (TryLocation(this.Resolve(store.Pointer, bindings), store.Value.Type) is not { } write
              || !IsOwnedRange(module, write))
            return Observation.Unknown;
          return ReferenceEquals(write.Root, target.Root) && write.Start <= target.Start && write.End >= target.End
            ? Observation.Killed : Observation.Clear;
        case IrCall call:
          return this.SummarizeCall(call, bindings);
        case IrIndirectBr or IrUnreachable:
          return Observation.Unknown;
        default:
          return IrEffects.ForInstruction(instruction).IsEffectFree ? Observation.Clear : Observation.Unknown;
      }
    }

    private Observation SummarizeCall(IrCall call, Dictionary<IrArgument, IrPointerIdentity?>? callerBindings) {
      if (call.Callee is not IrFunction callee || !this.CanEnter(call, callee))
        return Observation.Unknown;
      var bindings = new Dictionary<IrArgument, IrPointerIdentity?>(ReferenceEqualityComparer.Instance);
      for (var index = 0; index < call.ArgCount; ++index)
        if (callee.Parameters[index].Type.IsPointer)
          bindings[callee.Parameters[index]] = this.Resolve(call.GetOperand(index + 1), callerBindings);
      this._active.Add(callee);
      try {
        return this.SummarizeBlock(callee.Entry!, bindings, new(ReferenceEqualityComparer.Instance));
      } finally {
        this._active.Remove(callee);
      }
    }

    private Observation SummarizeBlock(IrBasicBlock block, Dictionary<IrArgument, IrPointerIdentity?>? bindings,
        Dictionary<IrBasicBlock, Observation> summaries, IrStore? candidate = null) {
      if (summaries.TryGetValue(block, out var cached))
        return cached;
      // An active cycle has no established must-write fact. Never infer one from itself.
      summaries[block] = Observation.Unknown;
      var result = this.SummarizeInstructions(block.Instructions, bindings, candidate);
      if (result == Observation.Clear)
        result = this.SummarizeSuccessors(block, bindings, summaries, candidate);
      return summaries[block] = result;
    }

    private Observation SummarizeSuccessors(IrBasicBlock block,
        Dictionary<IrArgument, IrPointerIdentity?>? bindings,
        Dictionary<IrBasicBlock, Observation> summaries, IrStore? candidate) {
      if (block.Terminator is IrRet)
        return Observation.Clear;
      if (block.Terminator is not (IrBr or IrCondBr or IrSwitch))
        return Observation.Unknown;
      var merged = Observation.Killed;
      foreach (var successor in block.Successors) {
        var result = this.SummarizeBlock(successor, bindings, summaries, candidate);
        if (result == Observation.Unknown)
          return Observation.Unknown;
        if (result == Observation.Clear)
          merged = Observation.Clear;
      }
      return merged;
    }

    private IrPointerIdentity? Resolve(IrValue pointer, Dictionary<IrArgument, IrPointerIdentity?>? bindings) {
      var identity = identities.TryResolve(pointer);
      if (identity is not { Root: IrArgument formal, ByteOffset: { } offset } || bindings is null)
        return identity;
      if (!bindings.TryGetValue(formal, out var actual)
          || actual is not { ByteOffset: { } start } resolved)
        return null;
      try {
        return resolved with { ByteOffset = checked(start + offset) };
      } catch (OverflowException) {
        return null;
      }
    }
  }
}
