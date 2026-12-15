namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>
/// Proves the complete use graph of a byte-backed local consists of bounded typed regions.
/// Clients may additionally admit exact root-level block operations; derived addresses never escape.
/// </summary>
internal static class AggregateRegionAnalysis {

  internal readonly record struct Region(long Offset, IrType Type, int Size) {
    public long End => this.Offset + this.Size;
  }

  internal readonly record struct Access(IrInstruction Instruction, Region Region);

  internal static bool TryDescribe(
      IrAlloca alloca, Func<IrCall, bool>? acceptsWholeCall, out List<Access> accesses, out List<IrInstruction> addresses, bool allowOverlap = false) {
    accesses = [];
    addresses = [];
    var identities = new IrPointerIdentityAnalysis();
    var pending = new Stack<(IrValue Pointer, long Offset)>();
    pending.Push((alloca, 0));
    while (pending.TryPop(out var point)) {
      foreach (var user in point.Pointer.Users) {
        switch (user) {
          case IrGep { ByteOffset: IrConstantInt } gep
              when ReferenceEquals(gep.BasePtr, point.Pointer):
          case IrCast { Op: IrCastOp.BitCast } cast
              when ReferenceEquals(cast.Value, point.Pointer) && cast.Type == point.Pointer.Type:
            // Pointer identity also checks fixed element stride, multiplication and addition overflow.
            if (user.Type != point.Pointer.Type
                || identities.TryResolve(user) is not { ByteOffset: long offset } identity
                || !ReferenceEquals(identity.Root, alloca) || offset < 0 || offset > alloca.Count)
              return false;
            addresses.Add(user);
            pending.Push((user, offset));
            break;

          case IrCall call when ReferenceEquals(point.Pointer, alloca) && acceptsWholeCall?.Invoke(call) == true:
            break;

          default:
            if (!TryAccess(user, point.Pointer, point.Offset, alloca.Count, out var region))
              return false;
            accesses.Add(new(user, region));
            break;
        }
      }
    }

    if (allowOverlap)
      return true;
    var regions = GetRegions(accesses);
    for (var i = 1; i < regions.Count; ++i)
      if (regions[i].Offset < regions[i - 1].End)
        return false; // distinct overlapping UNION/type-pun views need shared storage
    return true;
  }

  internal static List<Region> GetRegions(IEnumerable<Access> accesses)
    => accesses.Select(access => access.Region).Distinct().OrderBy(region => region.Offset).ToList();

  /// <summary>Returns singleton components of the interval-overlap graph in offset order.</summary>
  internal static List<Region> GetIndependentRegions(IEnumerable<Access> accesses) {
    var regions = GetRegions(accesses);
    var independent = new List<Region>();
    for (var first = 0; first < regions.Count;) {
      var end = regions[first].End;
      var next = first + 1;
      while (next < regions.Count && regions[next].Offset < end) {
        end = Math.Max(end, regions[next].End);
        ++next;
      }
      if (next == first + 1)
        independent.Add(regions[first]);
      first = next;
    }
    return independent;
  }

  private static bool TryAccess(
      IrInstruction instruction, IrValue pointer, long offset, int allocationSize, out Region region) {
    IrType? type = instruction switch {
      IrLoad load when ReferenceEquals(load.Pointer, pointer) => load.Type,
      IrStore store when ReferenceEquals(store.Pointer, pointer)
        && !ReferenceEquals(store.Value, pointer) => store.Value.Type,
      _ => null,
    };

    if (type is null || IrAliasAnalysis.StorageBytes(type) is not { } size
        || offset < 0 || offset > allocationSize - size) {
      region = default;
      return false;
    }

    region = new(offset, type, size);
    return true;
  }
}
