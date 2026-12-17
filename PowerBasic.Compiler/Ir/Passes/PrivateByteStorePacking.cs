using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Coalesces adjacent integer stores in a non-escaping, compiler-owned stack object.
/// Unlike generic POKE/AT memory, the alloca's distinct bytes are ordinary RAM:
/// independent stores may be reordered when every intervening memory access is
/// proven disjoint. Unknown effects always terminate the search.
/// </summary>
public static class PrivateByteStorePacking {
  private const int _MAX_WINDOW = 48;

  private readonly record struct CellWrite(IrStore Store, int Offset);

  public static int Run(IrFunction function, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(cost);
    return IrFunctionPassPipeline.RunStandalone(function, "private-byte-store-pack",
      (fn, analyses) => {
        var changed = RunCore(fn, analyses.Get(IrAnalyses.PointerIdentity),
          analyses.Get(IrAnalyses.PointerEscape),
          cost.MemoryScalarBits >= 32 ? 4 : 2);
        return changed == 0
          ? IrPassResult.Unchanged
          : IrPassResult.ChangedPreservingSets(changed, IrAnalysisSets.Cfg);
      });
  }

  private static int RunCore(IrFunction fn, IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape, int maxWidth) {
    if (fn.HasInlineAsm)
      return 0;
    var packed = 0;
    foreach (var block in fn.Blocks) {
      foreach (var initial in block.Instructions.OfType<IrStore>().ToArray()) {
        if (initial.Parent is null || !TryCell(initial, identities, escape, out var root,
              out var first))
          continue;

        var cellBytes = initial.Value.Type.Bits / 8;
        if (cellBytes * 2 > maxWidth)
          continue;
        var writes = new Dictionary<int, CellWrite> { [first.Offset] = first };
        var observations = new List<IrInstruction>();
        var instructions = block.Instructions.ToList();
        var at = instructions.IndexOf(initial);
        var visited = 0;

        foreach (var instruction in instructions.Skip(at + 1)) {
          if (++visited > _MAX_WINDOW)
            break;
          if (instruction is IrGep or IrCast { Op: IrCastOp.BitCast })
            continue;
          if (instruction is IrLoad { IsDeviceRead: false } load) {
            if (writes.Values.Any(write => MayAlias(write.Store, load, identities)))
              break;
            observations.Add(load);
            continue;
          }
          if (instruction is not IrStore { IsPackedMode13Write: false,
                IsPackedPrivateWrite: false } store)
            break;
          if (store.Value.Type.Bits == initial.Value.Type.Bits
              && TryCell(store, identities, escape, out var otherRoot, out var next)
              && ReferenceEquals(root, otherRoot)) {
            // Every operand must already be evaluated at the first store. Never hoist its definition.
            if (store.Value is IrInstruction def && ReferenceEquals(def.Parent, block)
                && instructions.IndexOf(def) >= at)
              break;
            if (writes.Keys.Any(offset => Math.Abs(offset - next.Offset) < cellBytes)
                || observations.Any(effect => MayAlias(next.Store, effect, identities)))
              break;
            writes.Add(next.Offset, next);
            continue;
          }
          if (writes.Values.Any(write => MayAlias(write.Store, store, identities)))
            break;
          observations.Add(store);
        }

        var selected = PickRun(writes, first.Offset, cellBytes, maxWidth);
        if (selected.Count < 2)
          continue;

        var start = selected[0].Offset;
        IrValue pointer = start == 0
          ? root
          : block.InsertBefore(new IrGep(root, new IrConstantInt(IrType.I32, start)), initial);
        var type = selected.Count * cellBytes == 4 ? IrType.U32 : IrType.U16;
        var value = PackValue(block, initial, selected, type, cellBytes * 8);
        block.InsertBefore(new IrStore(value, pointer) {
          IsPackedPrivateWrite = true,
        }, initial);
        foreach (var write in selected)
          write.Store.EraseFromParent();
        ++packed;
      }
    }
    if (packed != 0)
      Dce.Run(fn);
    return packed;
  }

  private static List<CellWrite> PickRun(Dictionary<int, CellWrite> writes,
      int firstOffset, int cellBytes, int maxWidth) {
    for (var width = maxWidth; width >= cellBytes * 2; width /= 2) {
      var count = width / cellBytes;
      for (var start = firstOffset - width + cellBytes; start <= firstOffset; start += cellBytes) {
        if (start < 0)
          continue;
        var offsets = Enumerable.Range(0, count).Select(index => start + index * cellBytes);
        if (offsets.All(writes.ContainsKey))
          return offsets.Select(offset => writes[offset]).ToList();
      }
    }
    return [];
  }

  private static IrValue PackValue(IrBasicBlock block, IrStore anchor,
      List<CellWrite> writes, IrType type, int cellBits) {
    if (writes.All(write => write.Store.Value is IrConstantInt)) {
      var pattern = writes.Select((write, index) =>
          (uint)((IrConstantInt)write.Store.Value).ZeroExtended << (index * cellBits))
        .Aggregate(0u, (bits, piece) => bits | piece);
      return new IrConstantInt(type, pattern);
    }

    // Keep the expression ordinary SSA. The selector recognizes this certified, single-use
    // packing tree and assembles it using the target's accumulator subregisters.
    IrValue result = block.InsertBefore(new IrCast(IrCastOp.ZExt, writes[0].Store.Value, type), anchor);
    for (var i = 1; i < writes.Count; ++i) {
      var piece = block.InsertBefore(new IrCast(IrCastOp.ZExt, writes[i].Store.Value, type), anchor);
      var shifted = block.InsertBefore(new IrBinary(IrBinaryOp.Shl, piece,
        new IrConstantInt(type, i * cellBits)), anchor);
      result = block.InsertBefore(new IrBinary(IrBinaryOp.Or, result, shifted), anchor);
    }
    return result;
  }

  private static bool TryCell(IrStore store, IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape, out IrAlloca root, out CellWrite write) {
    root = null!;
    write = default;
    if (store.IsPackedMode13Write || store.IsPackedPrivateWrite
        || store.Pointer.Type.AddressSpace != 0
        || store.Value.Type is not { IsInteger: true, Bits: 8 or 16 }
        || identities.TryResolve(store.Pointer) is not {
          Root: IrAlloca { Allocated: var element, Count: >= 1 } allocation,
          ByteOffset: >= 0 and <= int.MaxValue } location
        || element is not { IsInteger: true, Bits: 8 or 16 }
        || (long)allocation.Count * (element.Bits / 8) > 65536
        || location.ByteOffset!.Value + store.Value.Type.Bits / 8 > (long)allocation.Count * (element.Bits / 8)
        || !escape.DoesNotEscape(allocation))
      return false;
    root = allocation;
    write = new(store, (int)location.ByteOffset!.Value);
    return true;
  }

  private static bool MayAlias(IrStore write, IrInstruction other,
      IrPointerIdentityAnalysis identities) => other switch {
    IrLoad load => IrAliasAnalysis.MayAlias(
      write.Pointer, write.Value.Type, load.Pointer, load.Type, identities),
    IrStore store => IrAliasAnalysis.MayAlias(
      write.Pointer, write.Value.Type, store.Pointer, store.Value.Type, identities),
    _ => true,
  };
}
