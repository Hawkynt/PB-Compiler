using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Packs consecutive scalar copy/bitwise lanes after unrolling and constant address folding.
/// Runs only at the native SPEED boundary: the 386 selector keeps the complete dword live,
/// without introducing any scalar extraction or crossing a carry between lanes.
/// </summary>
public static class UnrolledLoadWidening {
  private readonly record struct Address(IrValue Root, long Offset);

  private sealed record Lane(IrStore Store, IrLoad Left, IrLoad? Right, IrBinaryOp? Op,
    Address Destination, Address Source, Address? Other, List<IrInstruction> Computation);

  public static int Run(IrFunction function, TargetCost cost) {
    ArgumentNullException.ThrowIfNull(function);
    ArgumentNullException.ThrowIfNull(cost);
    if (cost.MemoryScalarBits < 32 || cost.Objective != CostObjective.Speed
        || function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
      return 0;
    return IrFunctionPassPipeline.RunStandalone(function, "unrolled-load-widening", (fn, analyses) => {
      var changed = RunCore(fn, analyses.Get(IrAnalyses.PointerIdentity), analyses.Get(IrAnalyses.PointerEscape));
      return changed == 0 ? IrPassResult.Unchanged : IrPassResult.ChangedPreservingSets(changed, IrAnalysisSets.Cfg);
    });
  }

  private static int RunCore(IrFunction function, IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape) {
    var changed = 0;
    foreach (var block in function.Blocks) {
      var stores = block.Instructions.OfType<IrStore>().ToArray();
      for (var i = 0; i < stores.Length; ++i) {
        var bits = stores[i].Value.Type.Bits;
        if (bits is not (8 or 16) || !stores[i].Value.Type.IsInteger)
          continue;
        var count = 32 / bits;
        if (i + count > stores.Length)
          continue;
        var lanes = new List<Lane>(count);
        for (var j = 0; j < count; ++j) {
          if (Match(stores[i + j], block, bits, identities, escape) is not { } lane)
            break;
          lanes.Add(lane);
        }
        if (lanes.Count != count || !IsPacket(block, lanes, bits / 8))
          continue;
        Rewrite(block, lanes);
        ++changed;
        i += count - 1;
      }
    }
    if (changed != 0)
      Dce.Run(function);
    return changed;
  }

  private static Lane? Match(IrStore store, IrBasicBlock block, int bits,
      IrPointerIdentityAnalysis identities, IrPointerEscapeAnalysis escape) {
    if (store.Parent != block || store.IsPackedMode13Write || store.IsPackedPrivateWrite
        || !store.Value.Type.IsInteger || store.Value.Type.Bits != bits
        || Resolve(store.Pointer, bits, identities, escape) is not { } destination)
      return null;
    var nodes = new List<IrInstruction>();
    var value = store.Value;
    // BYTE expressions may have been promoted to INTEGER before truncation. For the bitwise
    // operators, the low bits are independent of either sign or zero extension.
    if (value is IrCast { Op: IrCastOp.Trunc } trunc && trunc.Value.Type.IsInteger
        && trunc.Value.Type.Bits > bits) {
      nodes.Add(trunc);
      value = trunc.Value;
    }
    IrValue lhs = value;
    IrValue? rhs = null;
    IrBinaryOp? operation = null;
    if (value is IrBinary binary) {
      if (binary.Op is not (IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor))
        return null;
      nodes.Add(binary);
      (lhs, rhs, operation) = (binary.Lhs, binary.Rhs, binary.Op);
    }
    if (MatchLoad(lhs, bits, nodes) is not { } left
        || Resolve(left.Pointer, bits, identities, escape) is not { } source)
      return null;
    IrLoad? right = null;
    Address? other = null;
    if (rhs is not null) {
      right = MatchLoad(rhs, bits, nodes);
      if (right is null || ReferenceEquals(left, right)
          || Resolve(right.Pointer, bits, identities, escape) is not { } address)
        return null;
      other = address;
    }
    if (nodes.Any(node => node.Parent != block || node.Users.Count != 1))
      return null;
    return new(store, left, right, operation, destination, source, other, nodes);
  }

  private static IrLoad? MatchLoad(IrValue value, int bits, List<IrInstruction> nodes) {
    if (value is IrCast { Op: IrCastOp.SExt or IrCastOp.ZExt } cast
        && cast.Type.IsInteger && cast.Type.Bits > bits) {
      nodes.Add(cast);
      value = cast.Value;
    }
    if (value is not IrLoad { IsDeviceRead: false } load || !load.Type.IsInteger || load.Type.Bits != bits)
      return null;
    nodes.Add(load);
    return load;
  }

  private static Address? Resolve(IrValue pointer, int bits, IrPointerIdentityAnalysis identities,
      IrPointerEscapeAnalysis escape) {
    if (pointer.Type != IrType.Ptr
        || identities.TryResolve(pointer) is not { IsUniqueObject: true, ByteOffset: >= 0 } location
        || !escape.DoesNotEscape(location.Root))
      return null;
    var (type, count) = location.Root switch {
      IrAlloca allocation => (allocation.Allocated, allocation.Count),
      IrGlobalVariable { Bytes: null, FloatingValues: null } global => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    var bytes = bits / 8;
    var size = (long)count * bytes;
    var offset = location.ByteOffset!.Value;
    if (!type.IsInteger || type.Bits != bits || size > 65536 || offset > size - bytes)
      return null;
    return new(location.Root, offset);
  }

  private static bool IsPacket(IrBasicBlock block, List<Lane> lanes, int bytes) {
    var first = lanes[0];
    for (var i = 1; i < lanes.Count; ++i) {
      var lane = lanes[i];
      if (lane.Op != first.Op || !Follows(first.Source, lane.Source, i * bytes)
          || !Follows(first.Destination, lane.Destination, i * bytes)
          || (first.Other is { } other
            ? lane.Other is not { } next || !Follows(other, next, i * bytes)
            : lane.Other is not null))
        return false;
    }
    if (ShiftedOverlap(first.Destination, first.Source)
        || first.Other is { } second && ShiftedOverlap(first.Destination, second))
      return false;

    // Each lane must execute in its own interval, with no unrelated memory access, call, trap
    // or scalar consumer between the first load and the last store. GEPs have no memory effect.
    var instructions = block.Instructions.ToList();
    var start = lanes[0].Computation.Min(node => instructions.IndexOf(node));
    foreach (var lane in lanes) {
      var end = instructions.IndexOf(lane.Store);
      if (end < start || lane.Computation.Any(node => {
        var at = instructions.IndexOf(node);
        return at < start || at >= end;
      }))
        return false;
      for (var i = start; i < end; ++i)
        if (instructions[i] is not IrGep && !lane.Computation.Contains(instructions[i]))
          return false;
      start = end + 1;
    }
    return true;
  }

  private static bool Follows(Address first, Address next, int distance)
    => ReferenceEquals(first.Root, next.Root) && next.Offset == first.Offset + distance;

  private static bool ShiftedOverlap(Address destination, Address source)
    => ReferenceEquals(destination.Root, source.Root)
      && destination.Offset != source.Offset && Math.Abs(destination.Offset - source.Offset) < 4;

  private static void Rewrite(IrBasicBlock block, List<Lane> lanes) {
    var first = lanes[0];
    IrValue Load(IrLoad original) => block.InsertBefore(
      new IrLoad(IrType.U32, original.Pointer) { IsPackedPrivateRead = true }, first.Store);
    var value = Load(first.Left);
    if (first.Op is { } operation)
      value = block.InsertBefore(new IrBinary(operation, value, Load(first.Right!)), first.Store);
    block.InsertBefore(new IrStore(value, first.Store.Pointer) { IsPackedPrivateWrite = true }, first.Store);
    foreach (var lane in lanes) {
      lane.Store.EraseFromParent();
      // The list is in consumer-before-producer order (trunc, binary, casts, loads).
      foreach (var node in lane.Computation)
        node.EraseFromParent();
    }
  }
}
