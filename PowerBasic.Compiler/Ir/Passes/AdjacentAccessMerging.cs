using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Proves adjacency before selection loses object provenance. Only complete integer lanes of
/// distinct, non-escaping frame objects may become one scalar transfer.
/// </summary>
public static class AdjacentAccessMerging {
  private const int _MAX_WINDOW = 48;

  private readonly record struct Location(IrAlloca Root, long Offset);

  public static int Run(IrFunction function, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(cost);
    return IrFunctionPassPipeline.RunStandalone(function, "adjacent-access-merge",
      (fn, analyses) => {
        var changed = Merge(fn, analyses.Get(IrAnalyses.PointerIdentity),
          analyses.Get(IrAnalyses.PointerEscape), cost.MemoryScalarBits >= 32 ? 4 : 2);
        return changed == 0 ? IrPassResult.Unchanged
          : IrPassResult.ChangedPreservingSets(changed, IrAnalysisSets.Cfg);
      });
  }

  private static int Merge(IrFunction function, IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape, int maxWidth) {
    var changed = 0;
    foreach (var block in function.Blocks) {
      var instructions = block.Instructions.ToArray();
      for (var i = 0; i < instructions.Length; ++i) {
        var first = instructions[i];
        if (first.Parent is null)
          continue;
        if (first is IrLoad { Type.IsInteger: true } load && load.Type.Bits is 8 or 16) {
          var lane = load.Type.Bits / 8;
          for (var width = maxWidth; width > lane; width /= 2) {
            if (!TryCopy(block, instructions, i, lane, width, identities, escape))
              continue;
            ++changed;
            break;
          }
        } else if (maxWidth == 4 && first is IrStore store
            && TryWordStore(block, instructions, i, store, identities, escape)) {
          ++changed;
        }
      }
    }
    if (changed != 0)
      Dce.Run(function);
    return changed;
  }

  private static bool TryCopy(IrBasicBlock block, IrInstruction[] instructions, int start,
      int lane, int width, IrPointerIdentityAnalysis identities, IrPointerEscapeAnalysis escape) {
    var count = width / lane;
    var window = AccessWindow(instructions, start, 2 * count);
    if (window.Count != 2 * count)
      return false;
    var loads = window.OfType<IrLoad>().ToArray();
    var stores = window.OfType<IrStore>().ToArray();
    if (loads.Length != count || stores.Length != count
        || !TryLocation(loads[0].Pointer, width, identities, escape, out var source)
        || !TryLocation(stores[0].Pointer, width, identities, escape, out var target)
        || ReferenceEquals(source.Root, target.Root))
      return false;

    for (var i = 0; i < count; ++i) {
      var load = loads[i];
      var store = stores[i];
      if (!load.Type.IsInteger || load.Type.Bits != lane * 8 || load.IsDeviceRead
          || store.IsPackedMode13Write || store.IsPackedPrivateWrite
          || load.Users.Count != 1 || !ReferenceEquals(store.Value, load)
          || !ReferenceEquals(load.Users[0], store)
          || window.IndexOf(load) >= window.IndexOf(store)
          || !IsLane(load.Pointer, source, i * lane, identities)
          || !IsLane(store.Pointer, target, i * lane, identities))
        return false;
    }

    // All the original accesses are to disjoint private objects. At the final store both
    // first-lane addresses dominate, and no intervening instruction can observe the copy.
    var anchor = stores[^1];
    var type = width == 4 ? IrType.U32 : IrType.U16;
    var packed = block.InsertBefore(new IrLoad(type, loads[0].Pointer), anchor);
    block.InsertBefore(new IrStore(packed, stores[0].Pointer), anchor);
    foreach (var store in stores)
      store.EraseFromParent();
    foreach (var load in loads)
      load.EraseFromParent();
    return true;
  }

  private static bool TryWordStore(IrBasicBlock block, IrInstruction[] instructions, int start,
      IrStore first, IrPointerIdentityAnalysis identities, IrPointerEscapeAnalysis escape) {
    if (!TryWord(first, out var low)
        || !TryLocation(first.Pointer, 4, identities, escape, out var target))
      return false;
    var window = AccessWindow(instructions, start, 2);
    if (window.Count != 2 || window[1] is not IrStore second
        || !TryWord(second, out var high) || !IsLane(second.Pointer, target, 2, identities))
      return false;
    var bits = (uint)low | (uint)high << 16;
    block.InsertBefore(new IrStore(new IrConstantInt(IrType.U32, bits), first.Pointer) {
      IsPackedPrivateWrite = true,
    }, second);
    first.EraseFromParent();
    second.EraseFromParent();
    return true;
  }

  private static bool TryWord(IrStore store, out ushort word) {
    word = 0;
    if (store.IsPackedMode13Write || store.IsPackedPrivateWrite
        || store.Value is not IrConstantInt { Type.IsInteger: true, Type.Bits: 16 } constant)
      return false;
    word = unchecked((ushort)constant.ZeroExtended);
    return true;
  }

  private static List<IrInstruction> AccessWindow(IrInstruction[] instructions, int start, int count) {
    var accesses = new List<IrInstruction>(count);
    for (var i = start; i < instructions.Length && i - start < _MAX_WINDOW; ++i) {
      var instruction = instructions[i];
      if (instruction.Parent is null)
        break;
      if (instruction is IrGep or IrCast { Op: IrCastOp.BitCast })
        continue;
      if (instruction is not (IrLoad or IrStore))
        break;
      accesses.Add(instruction);
      if (accesses.Count == count)
        break;
    }
    return accesses;
  }

  private static bool TryLocation(IrValue pointer, int width, IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape, out Location location) {
    location = default;
    if (pointer.Type != IrType.Ptr
        || identities.TryResolve(pointer) is not {
          Root: IrAlloca { Allocated.IsInteger: true, Count: > 0 } root,
          ByteOffset: { } offset }
        || root.Allocated.Bits is not (8 or 16)
        || !escape.DoesNotEscape(root))
      return false;
    var bytes = (long)root.Count * (root.Allocated.Bits / 8);
    if (bytes > short.MaxValue || offset < 0 || offset > bytes - width || offset % width != 0)
      return false;
    location = new(root, offset);
    return true;
  }

  private static bool IsLane(IrValue pointer, Location first, int delta,
      IrPointerIdentityAnalysis identities)
    => pointer.Type == IrType.Ptr && identities.TryResolve(pointer) is { } location
      && ReferenceEquals(location.Root, first.Root) && location.ByteOffset == first.Offset + delta;
}
