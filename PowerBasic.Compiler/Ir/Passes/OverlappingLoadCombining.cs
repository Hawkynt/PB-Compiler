using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0138: forward a sliding window's preceding element across the backedge. The seed is
/// an in-bounds read of the same object, made only when the counted loop is known to run.
/// </summary>
public static class OverlappingLoadCombining {

  private sealed record Access(IrLoad Load, IrLoopDependenceAnalysis.AffineAddress Address);

  public static int Run(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
      return 0;

    var changed = 0;
    foreach (var header in function.Blocks.ToArray())
      if (TryForward(function, header))
        ++changed;
    return changed;
  }

  private static bool TryForward(IrFunction function, IrBasicBlock header) {
    if (header.Terminator is not IrCondBr { Condition: IrCmp {
          Pred: IrCmpPred.Slt or IrCmpPred.Sle or IrCmpPred.Sgt or IrCmpPred.Sge,
          Lhs: IrPhi counter, Rhs: IrConstantInt limit } }
        || counter.Type is not { IsInteger: true, Signed: true, Bits: 16 or 32 }
        || header.Instructions.Any(i => i is not (IrPhi or IrCmp or IrCondBr))
        || CountedLoop.Match(function, header) is not { Trips: > 1 } loop
        || loop.Preheader.Terminator is not IrBr
        || counter.IncomingFrom(loop.Preheader) is not IrConstantInt initial
        || CountedLoop.Truncate(counter.Type, initial.Value) != initial.Value
        || CountedLoop.Truncate(counter.Type, limit.Value) != limit.Value
        || !IsStraightLine(loop)
        || !IrLoopDependenceAnalysis.TryInduction(loop, out var start, out var step))
      return false;

    var instructions = loop.Region.SelectMany(block => block.Instructions).ToArray();
    // Calls can change storage, enter an error handler or perform device I/O. Do not rely on
    // an inferred lack of aliasing for any unknown memory access or lifetime change.
    if (instructions.Any(i => i is IrCall or IrInlineAsm or IrAlloca
          or IrLoad { IsDeviceRead: true } or IrStore { IsPackedMode13Write: true }))
      return false;

    var loads = new List<Access>();
    foreach (var load in instructions.OfType<IrLoad>())
      if (load.Type is { IsInteger: true, Bits: 8 or 16 or 32 }
          && !load.HasNoUsers
          && TryBounded(loop, new(load, load.Pointer, load.Type, false), start, step, out var address))
        loads.Add(new(load, address));

    foreach (var previous in loads)
      foreach (var current in loads)
        if (Matches(previous, current)
            && instructions.OfType<IrStore>().All(store => IsDisjoint(loop, previous, current, store, start, step))) {
          Forward(loop, previous, current);
          return true;
        }
    return false;
  }

  private static bool IsStraightLine(CountedLoop loop) {
    // Every non-header block runs once per iteration: no early exit, bypassed load,
    // inner loop or alternate entry. The header has already been checked for pure work.
    var prior = loop.Header;
    var at = ((IrCondBr)loop.Header.Terminator!).IfTrue;
    var visited = new HashSet<IrBasicBlock>();
    while (!ReferenceEquals(at, loop.Header)) {
      if (!loop.Region.Contains(at) || !visited.Add(at)
          || at.Predecessors.Count() != 1 || !ReferenceEquals(at.Predecessors.Single(), prior)
          || at.Terminator is not IrBr branch)
        return false;
      prior = at;
      at = branch.Target;
    }
    return ReferenceEquals(prior, loop.Latch) && visited.Count == loop.Region.Count - 1;
  }

  private static bool TryBounded(CountedLoop loop, IrLoopMemoryAccess access, long start, long step,
      out IrLoopDependenceAnalysis.AffineAddress address) {
    if (!IrLoopDependenceAnalysis.TryAddress(loop, access, start, step, out address)
        || access.Pointer.Type.IsFarPointer)
      return false;

    var (type, count) = address.Root switch {
      IrAlloca allocation => (allocation.Allocated, allocation.Count),
      IrGlobalVariable { Bytes: null, FloatingValues: null } global => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    if (count <= 0 || IrAliasAnalysis.StorageBytes(type) is not { } elementBytes)
      return false;

    // Keep the proof valid for the 16-bit native target as well. A bounded mathematical
    // displacement must also be a representable near-object byte displacement.
    var capacity = (long)elementBytes * count;
    if (capacity > 32768 || !TryRange(address, loop.Trips, out var lo, out var end))
      return false;
    return lo >= 0 && end <= capacity;
  }

  private static bool TryRange(IrLoopDependenceAnalysis.AffineAddress address, long trips,
      out long lo, out long end) {
    lo = end = 0;
    try {
      var last = checked(address.Constant + checked(address.Stride * (trips - 1)));
      lo = Math.Min(address.Constant, last);
      end = checked(Math.Max(address.Constant, last) + address.Bytes);
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool Matches(Access previous, Access current) {
    var p = previous.Address;
    var c = current.Address;
    return p.Stride != 0 && p.Stride == c.Stride
      && previous.Load.Type.Equals(current.Load.Type)
      && ReferenceEquals(p.Root, c.Root)
      && c.Constant - p.Constant == c.Stride;
  }

  private static bool IsDisjoint(CountedLoop loop, Access previous, Access current, IrStore store,
      long start, long step) {
    if (!TryBounded(loop, new(store, store.Pointer, store.Value.Type, true), start, step, out var write))
      return false;
    if (!ReferenceEquals(previous.Address.Root, write.Root))
      return IrAliasAnalysis.Alias(previous.Address.Root, previous.Load.Type, write.Root, store.Value.Type)
        == IrAliasResult.NoAlias;

    // A conservative whole-loop range check, not a same-iteration alias query:
    // a write after the current read could invalidate the next iteration's carry.
    return TryRange(write, loop.Trips, out var writeLo, out var writeEnd)
      && TryRange(previous.Address, loop.Trips, out var previousLo, out var previousEnd)
      && TryRange(current.Address, loop.Trips, out var currentLo, out var currentEnd)
      && (writeEnd <= Math.Min(previousLo, currentLo) || writeLo >= Math.Max(previousEnd, currentEnd));
  }

  private static void Forward(CountedLoop loop, Access previous, Access current) {
    var preheader = loop.Preheader;
    var address = previous.Address;
    IrValue pointer = address.Constant == 0 ? address.Root
      : preheader.InsertBefore(new IrGep(address.Root, new IrConstantInt(IrType.I16, address.Constant)),
        preheader.Terminator!);
    var seed = preheader.InsertBefore(new IrLoad(previous.Load.Type, pointer), preheader.Terminator!);
    var carry = loop.Header.AppendPhi(new IrPhi(previous.Load.Type) { Name = "window.previous" });
    carry.AddIncoming(seed, preheader);
    carry.AddIncoming(current.Load, loop.Latch);
    previous.Load.ReplaceAllUsesWith(carry);
    previous.Load.EraseFromParent();
  }
}
