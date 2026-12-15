using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0143: pack isomorphic straight-line word assignments into the native O0026 kernels.
/// Store-rooted matching requires contiguous, in-bounds load and store streams; unknown effects
/// and shifted overlaps retain scalar order. No gather, shuffle or partial-vector setup is needed.
/// </summary>
public static class PackedSlpVectorization {
  private readonly record struct Address(IrValue Root, long Offset) {
    public bool Follows(Address previous)
      => ReferenceEquals(this.Root, previous.Root) && this.Offset == previous.Offset + 2;

    public bool IsIndependentOf(Address other, int bytes)
      => !ReferenceEquals(this.Root, other.Root) || this.Offset == other.Offset
        || this.Offset + bytes <= other.Offset || other.Offset + bytes <= this.Offset;
  }

  private sealed record Lane(IrStore Store, IrBinary Operation, IrLoad Left, IrLoad Right,
    Address Destination, Address A, Address B);

  /// <summary>Rewrites full-width packs in a native function; returns the number of packs.</summary>
  public static int Run(IrFunction function, int vectorBytes) {
    ArgumentNullException.ThrowIfNull(function);
    if (vectorBytes is not (8 or 16 or 32 or 64) || function.IsDeclaration
        || function.HasErrorHandler || function.HasInlineAsm || function.Module is not { } module)
      return 0;

    var count = 0;
    var identities = new IrPointerIdentityAnalysis();
    foreach (var block in function.Blocks) {
      var instructions = block.Instructions.ToArray();
      var positions = instructions.Select((instruction, index) => (instruction, index))
        .ToDictionary(pair => pair.instruction, pair => pair.index);
      var stores = instructions.OfType<IrStore>().ToArray();
      var lanes = vectorBytes / 2;
      for (var i = 0; i + lanes <= stores.Length;) {
        if (TryPack(stores.AsSpan(i, lanes), block, instructions, positions, identities) is not { } pack) {
          ++i;
          continue;
        }
        Rewrite(module, block, pack, positions);
        ++count;
        i += lanes;
      }
    }
    return count;
  }

  private static List<Lane>? TryPack(ReadOnlySpan<IrStore> stores, IrBasicBlock block,
      IrInstruction[] instructions, Dictionary<IrInstruction, int> positions,
      IrPointerIdentityAnalysis identities) {
    var pack = new List<Lane>(stores.Length);
    foreach (var store in stores) {
      if (Match(store, block, identities) is not { } lane)
        return null;
      if (pack.Count > 0) {
        var previous = pack[^1];
        if (lane.Operation.Op != previous.Operation.Op || !lane.Destination.Follows(previous.Destination))
          return null;
        if (!lane.A.Follows(previous.A) || !lane.B.Follows(previous.B)) {
          if (lane.Operation.Op == IrBinaryOp.Sub || !lane.B.Follows(previous.A)
              || !lane.A.Follows(previous.B))
            return null;
          lane = lane with { Left = lane.Right, Right = lane.Left, A = lane.B, B = lane.A };
        }
      }
      pack.Add(lane);
    }

    var first = pack[0];
    var bytes = stores.Length * 2;
    if (!first.Destination.IsIndependentOf(first.A, bytes)
        || !first.Destination.IsIndependentOf(first.B, bytes))
      return null;

    var members = Members(pack);
    if (members.Any(member => member.Users.Any(user => !members.Contains(user))))
      return null;
    // Moving the reads and writes to one call is safe only when the whole interval contains
    // nothing but those lane operations and pure address calculations.
    var start = members.Min(member => positions[member]);
    var end = positions[pack[^1].Store];
    for (var i = start; i <= end; ++i)
      if (!members.Contains(instructions[i]) && instructions[i] is not IrGep)
        return null;
    return pack;
  }

  private static Lane? Match(IrStore store, IrBasicBlock block, IrPointerIdentityAnalysis identities) {
    if (store.Parent != block || store.IsPackedMode13Write || store.IsPackedPrivateWrite
        || store.Value is not IrBinary { Type: { IsInteger: true, Bits: 16 },
          Lhs: IrLoad { IsDeviceRead: false } left, Rhs: IrLoad { IsDeviceRead: false } right } operation
        || PackedLoopVectorization.KernelFor(operation.Op) is null
        || operation.Parent != block || left.Parent != block || right.Parent != block
        || left.Type is not { IsInteger: true, Bits: 16 } || right.Type is not { IsInteger: true, Bits: 16 }
        || Resolve(store.Pointer, identities) is not { } destination
        || Resolve(left.Pointer, identities) is not { } a || Resolve(right.Pointer, identities) is not { } b)
      return null;
    return new(store, operation, left, right, destination, a, b);
  }

  private static Address? Resolve(IrValue pointer, IrPointerIdentityAnalysis identities) {
    if (pointer.Type != IrType.Ptr
        || identities.TryResolve(pointer) is not { IsUniqueObject: true, ByteOffset: >= 0 } location)
      return null;
    var size = location.Root switch {
      IrAlloca slot when IrAliasAnalysis.StorageBytes(slot.Allocated) is { } bytes
        => (long)slot.Count * bytes,
      IrGlobalVariable { HasConstantInitializer: false } global
        when IrAliasAnalysis.StorageBytes(global.ValueType) is { } bytes => (long)global.Count * bytes,
      _ => 0L,
    };
    var offset = location.ByteOffset!.Value;
    // Near addresses are 16-bit. Never let a malformed displacement wrap into another object.
    return offset <= size - 2 && offset <= ushort.MaxValue - 1
      ? new(location.Root, offset) : null;
  }

  private static HashSet<IrInstruction> Members(List<Lane> pack) {
    var members = new HashSet<IrInstruction>();
    foreach (var lane in pack) {
      members.Add(lane.Left);
      members.Add(lane.Right);
      members.Add(lane.Operation);
      members.Add(lane.Store);
    }
    return members;
  }

  private static void Rewrite(IrModule module, IrBasicBlock block, List<Lane> pack,
      Dictionary<IrInstruction, int> positions) {
    var first = pack[0];
    var members = Members(pack);
    var anchor = members.MinBy(member => positions[member])!;
    IrValue Start(Address address) => address.Offset == 0 ? address.Root
      : block.InsertBefore(new IrGep(address.Root, new IrConstantInt(IrType.I32, address.Offset)), anchor);
    var kernel = PackedLoopVectorization.GetOrCreateKernel(module,
      PackedLoopVectorization.KernelFor(first.Operation.Op)!);
    block.InsertBefore(new IrCall(IrType.Void, kernel,
      [Start(first.Destination), Start(first.A), Start(first.B), new IrConstantInt(IrType.I16, pack.Count)]), anchor);
    foreach (var member in members.OrderByDescending(member => positions[member]))
      member.EraseFromParent();
  }
}
