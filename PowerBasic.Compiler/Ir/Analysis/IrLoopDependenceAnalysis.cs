using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>The observable memory-order relationship between two loop accesses.</summary>
public enum IrDependenceKind {
  /// <summary>A write supplies a later read (RAW / true dependence).</summary>
  Flow,
  /// <summary>A read must happen before a later write (WAR / anti-dependence).</summary>
  Anti,
  /// <summary>Two writes must retain their order (WAW / output dependence).</summary>
  Output,
}

/// <summary>
/// One component of a dependence direction vector, comparing source and sink iteration ordinals.
/// </summary>
public enum IrDependenceDirection {
  Less,
  Equal,
  Greater,
}

/// <summary>A load or store inside the analyzed loop.</summary>
public sealed record IrLoopMemoryAccess(IrInstruction Instruction, IrValue Pointer, IrType AccessType, bool Writes);

/// <summary>
/// A proven dependence from <see cref="Source"/> to <see cref="Sink"/>. <see cref="Distance"/> is the
/// sink iteration minus the source iteration at the analyzed loop level; it is zero for a dependence
/// within one iteration and positive for every loop-carried dependence in the single-level analysis.
/// </summary>
public sealed record IrLoopDependence(
  IrLoopMemoryAccess Source,
  IrLoopMemoryAccess Sink,
  IrDependenceKind Kind,
  IrDependenceDirection Direction,
  long Distance);

/// <summary>The dependence facts for one recognized counted loop.</summary>
public sealed record IrLoopDependenceInfo(
  IrBasicBlock Header,
  IrPhi Counter,
  long Trips,
  IReadOnlyList<IrLoopMemoryAccess> Accesses,
  IReadOnlyList<IrLoopDependence> Dependences,
  bool IsComplete) {

  /// <summary>True when at least one proven dependence crosses an iteration boundary.</summary>
  public bool HasLoopCarriedDependence => this.Dependences.Any(d => d.Distance != 0);
}

/// <summary>One feasible nested dependence, in original lexicographic execution order.</summary>
public sealed record IrLoopDirectionDependence(
  IrLoopMemoryAccess Source,
  IrLoopMemoryAccess Sink,
  IrDependenceKind Kind,
  IReadOnlyList<IrDependenceDirection> Directions);

/// <summary>Dependence directions for a rectangular counted nest, ordered outermost to innermost.</summary>
public sealed record IrLoopNestDependenceInfo(
  IReadOnlyList<IrBasicBlock> Headers,
  IReadOnlyList<long> Trips,
  IReadOnlyList<IrLoopMemoryAccess> Accesses,
  IReadOnlyList<IrLoopDirectionDependence> Dependences,
  bool IsComplete) {

  /// <summary>True when a proven conflict crosses at least one iteration boundary.</summary>
  public bool HasLoopCarriedDependence => this.Dependences.Any(d =>
    d.Directions.Any(direction => direction != IrDependenceDirection.Equal));
}

/// <summary>
/// O0172 — width-aware affine memory dependence analysis for counted loops and rectangular nests.
/// Independence requires a complete result: unknown roots, wrapping arithmetic, unknown memory
/// effects and exhausted solver budgets must not be interpreted as absence of dependences.
/// </summary>
public static class IrLoopDependenceAnalysis {

  private const int _MAX_AFFINE_DEPTH = 16;

  private const int _MAX_NEST_DEPTH = 6;

  private readonly record struct Induction(IrPhi Counter, long Start, long Step, long Trips);
  private readonly record struct Affine(long[] Strides, long Constant) {
    public bool IsConstant => this.Strides.All(stride => stride == 0);
  }
  internal readonly record struct AffineAddress(IrValue Root, long[] Strides, long Constant, int Bytes) {
    /// <summary>The byte stride of a single-loop address (the only dimension of its domain).</summary>
    public long Stride => this.Strides[0];
  }

  /// <summary>
  /// Analyzes the counted loop headed by <paramref name="header"/>. Returns null when the header is not
  /// a loop shape understood by <see cref="CountedLoop"/>; otherwise returns conservative dependence
  /// information, with <see cref="IrLoopDependenceInfo.IsComplete"/> saying whether every relevant
  /// memory pair was decided.
  /// </summary>
  public static IrLoopDependenceInfo? Analyze(IrFunction fn, IrBasicBlock header) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(header);

    if (fn.HasErrorHandler || fn.HasInlineAsm || CountedLoop.Match(fn, header) is not { } loop)
      return null;

    var accesses = CollectAccesses(fn, loop);
    var complete = !HasUnknownMemoryEffect(loop);
    var natural = IrLoopAnalysis.Build(fn, IrDominators.Build(fn)).Loops
      .FirstOrDefault(candidate => ReferenceEquals(candidate.Header, header));
    if (natural is null || natural.SubLoops.Count != 0 || !loop.Region.SetEquals(natural.Blocks)
        || !loop.RunsItsFullCount(fn) || !HasOnlyCountedBackedges(loop.Region, [loop])
        || accesses.Any(access => ReferenceEquals(access.Instruction.Parent, header))
        || !TryInduction(loop, out var induction))
      return new(loop.Header, loop.Counter, loop.Trips, accesses, [], false);

    Induction[] domain = [induction];

    var addresses = new Dictionary<IrLoopMemoryAccess, AffineAddress?>(ReferenceEqualityComparer.Instance);
    AffineAddress? AddressOf(IrLoopMemoryAccess access) {
      if (addresses.TryGetValue(access, out var cached))
        return cached;
      AffineAddress? address = TryAddress(loop, access, domain, out var matched) ? matched : null;
      addresses[access] = address;
      return address;
    }

    var found = new HashSet<IrLoopDependence>();
    for (var i = 0; i < accesses.Count; ++i)
      for (var j = i; j < accesses.Count; ++j) {
        var first = accesses[i];
        var second = accesses[j];
        if (!first.Writes && !second.Writes)
          continue;

        if (IrAliasAnalysis.Alias(first.Pointer, first.AccessType, second.Pointer, second.AccessType)
            == IrAliasResult.NoAlias)
          continue;

        if (AddressOf(first) is not { } a || AddressOf(second) is not { } b
            || !ReferenceEquals(a.Root, b.Root)) {
          complete = false;
          continue;
        }

        var distances = FindDistances(a, b, loop.Trips);
        if (distances is null) {
          complete = false;
          continue;
        }

        foreach (var distance in distances)
          AddDependence(found, first, second, distance, ref complete);
      }

    return new(loop.Header, loop.Counter, loop.Trips, accesses, found
      .OrderBy(d => d.Distance)
      .ThenBy(d => d.Kind)
      .ToList(), complete);
  }

  /// <summary>Proves that every access lies entirely in ordinary fixed storage throughout the loop.</summary>
  internal static bool AreWithinFixedObjects(CountedLoop loop, IReadOnlyList<IrLoopMemoryAccess> accesses) {
    if (!TryInduction(loop, out var induction))
      return false;
    Induction[] domain = [induction];
    foreach (var access in accesses) {
      if (!TryAddress(loop, access, domain, out var address))
        return false;
      var (type, count) = address.Root switch {
        IrAlloca alloca => (alloca.Allocated, alloca.Count),
        IrGlobalVariable global => (global.ValueType, global.Count),
        _ => (IrType.Void, 0),
      };
      if (IrAliasAnalysis.StorageBytes(type) is not { } bytes || count <= 0
          || !TryRange(new Affine(address.Strides, address.Constant), domain, out var lo, out var hi)
          || lo < 0 || address.Bytes > (long)bytes * count || hi > (long)bytes * count - address.Bytes)
        return false;
    }
    return true;
  }

  /// <summary>
  /// Fusion changes the order of first-loop iteration i and second-loop iteration j exactly when
  /// firstOffset+i > secondOffset+j. Check every conflicting pair in that triangular domain, not just same-iteration aliases.
  /// Only in-bounds accesses to compiler-owned ordinary storage participate.
  /// </summary>
  internal static bool CanFuse(IrFunction fn, CountedLoop first, CountedLoop second,
      long firstOffset, long secondOffset) {
    if (!TryFusionAddresses(fn, first, out var a)
        || !TryFusionAddresses(fn, second, out var b))
      return false;

    foreach (var (firstAccess, firstAddress) in a)
      foreach (var (secondAccess, secondAddress) in b) {
        if ((!firstAccess.Writes && !secondAccess.Writes)
            || !ReferenceEquals(firstAddress.Root, secondAddress.Root))
          continue;
        if (HasReversedDependence(firstAddress, secondAddress, first.Trips, second.Trips, firstOffset, secondOffset))
          return false;
      }
    return true;
  }

  /// <summary>
  /// Proves that two complete loop regions may execute concurrently. Each loop retains its own
  /// iteration order; only cross-region conflicts matter. Bounding intervals conservatively cover
  /// even non-unit affine strides. Unknown footprints are never treated as disjoint.
  /// </summary>
  internal static bool CanRunConcurrently(IrFunction fn, CountedLoop first, CountedLoop second) {
    if (!TryTaskFootprints(fn, first, out var a) || !TryTaskFootprints(fn, second, out var b))
      return false;
    foreach (var left in a)
      foreach (var right in b)
        if ((left.Writes || right.Writes) && ReferenceEquals(left.Root, right.Root)
            && left.Start < right.End && right.Start < left.End)
          return false;
    return a.Any(access => access.Writes) && b.Any(access => access.Writes);
  }

  private readonly record struct TaskFootprint(IrGlobalVariable Root, long Start, long End, bool Writes);

  private static bool TryTaskFootprints(IrFunction fn, CountedLoop loop, out List<TaskFootprint> footprints) {
    footprints = [];
    if (!TryInduction(loop, out Induction induction) || !TryFusionAddresses(fn, loop, out var addresses))
      return false;
    Induction[] domain = [induction];
    foreach (var (access, address) in addresses) {
      if (address.Root is not IrGlobalVariable global || fn.Module is not { } module
          || !module.Globals.Contains(global) || !global.ValueType.IsInteger
          || global.ValueType.Bits is not (8 or 16 or 32 or 64)
          || !Equals(access.AccessType, global.ValueType)
          || address.Stride % address.Bytes != 0 || address.Constant % address.Bytes != 0
          || !TryRange(new(address.Strides, address.Constant), domain, out var lo, out var hi))
        return false;
      footprints.Add(new(global, lo, checked(hi + address.Bytes), access.Writes));
    }
    return true;
  }

  /// <summary>Proves that pipeline memory accesses are aligned, in-bounds typed global storage.</summary>
  internal static bool HasBoundedPipelineAccesses(IrFunction fn, CountedLoop loop)
    => TryFusionAddresses(fn, loop, out var addresses)
      && addresses.All(pair => pair.Address.Root is IrGlobalVariable global
        && global.ValueType == pair.Access.AccessType
        && pair.Address.Stride % pair.Address.Bytes == 0
        && pair.Address.Constant % pair.Address.Bytes == 0);

  /// <summary>
  /// O0318: every iteration accesses the corresponding whole element of one ordinary global array.
  /// Use the same wrap-free byte-address and storage proof as loop fusion.
  /// </summary>
  internal static (IrGlobalVariable Global, int ElementBytes)? FindNumaArray(IrFunction fn, CountedLoop loop) {
    if (!TryFusionAddresses(fn, loop, out var addresses) || addresses.Count == 0
        || !addresses.Any(pair => pair.Access.Writes)
        || addresses[0].Address.Root is not IrGlobalVariable {
          IsZeroInitialized: true, HasConstantInitializer: false
        } global
        || global.Count != loop.Trips
        || !(global.ValueType.IsInteger && global.ValueType.Bits is 8 or 16 or 32 or 64
          || global.ValueType.IsIeeeFloat && global.ValueType.Bits is 32 or 64)
        || IrAliasAnalysis.StorageBytes(global.ValueType) is not { } bytes
        || (long)bytes * global.Count < 65536)
      return null;

    foreach (var (access, address) in addresses)
      if (!ReferenceEquals(address.Root, global)
          || !Equals(access.AccessType, global.ValueType)
          || address.Constant != 0 || address.Stride != bytes || address.Bytes != bytes)
        return null;

    return (global, bytes);
  }

  /// <summary>
  /// Proves the first byte offset of every ordinary word access in a packed loop.
  /// Unlike sampling the first few iterations, the affine proof covers the complete
  /// counted domain, every intermediate's integer width and the underlying storage.
  /// </summary>
  internal static bool TryPackedWordStarts(IrFunction fn, IrBasicBlock header,
      out Dictionary<IrInstruction, (IrValue Root, long Offset)> starts) {
    starts = new(ReferenceEqualityComparer.Instance);
    if (CountedLoop.Match(fn, header) is not { } loop || !TryFusionAddresses(fn, loop, out var addresses))
      return false;
    foreach (var (access, address) in addresses) {
      if (address.Stride != 2 || address.Bytes != 2 || address.Root.Type.IsFarPointer)
        return false;
      starts.Add(access.Instruction, (address.Root, address.Constant));
    }
    return true;
  }

  private static bool TryFusionAddresses(IrFunction fn, CountedLoop loop,
      out List<(IrLoopMemoryAccess Access, AffineAddress Address)> addresses) {
    addresses = [];
    if (!TryInduction(loop, out var induction))
      return false;
    Induction[] domain = [induction];
    foreach (var access in CollectAccesses(fn, loop)) {
      if (access.Instruction is IrLoad { IsDeviceRead: true }
          || access.Instruction is IrStore { IsPackedMode13Write: true }
          || !TryAddress(loop, access, domain, out var address)
          || !IsWithinStorage(fn, address, domain))
        return false;
      addresses.Add((access, address));
    }
    return true;
  }

  /// <summary>A complete, in-bounds ascending word range in compiler-owned storage.</summary>
  internal static (IrValue Root, long Offset)? ContiguousWordRange(
      IrFunction fn, CountedLoop loop, IrLoopMemoryAccess access) {
    if (access.Pointer.Type.IsFarPointer || !TryInduction(loop, out Induction induction) || induction.Step != 1
        || !TryAddress(loop, access, [induction], out var address) || address.Stride != 2 || address.Bytes != 2
        || !IsWithinStorage(fn, address, [induction])
        || address.Constant + loop.Trips * 2 > 65536)
      return null;
    return (address.Root, address.Constant);
  }

  /// <summary>Proves a unit-stride read of ordinary near storage over the entire counted loop.</summary>
  internal static bool TryContiguousRead(IrFunction fn, CountedLoop loop, IrLoad load,
      out IrValue root, out long offset) {
    root = null!;
    offset = 0;
    if (load.IsDeviceRead || load.Pointer.Type.IsFarPointer
        || !TryInduction(loop, out Induction induction)
        || !TryAddress(loop, new(load, load.Pointer, load.Type, false), [induction], out var address)
        || address.Stride != address.Bytes || address.Root.Type.IsFarPointer
        || !IsWithinStorage(fn, address, [induction])
        || address.Constant + (Int128)address.Bytes * loop.Trips > ushort.MaxValue + 1L)
      return false;
    root = address.Root;
    offset = address.Constant;
    return true;
  }

  // A GPU transfer must cover exactly the contiguous slice touched by every logical iteration.
  internal static IrValue? ContiguousStorage(IrFunction function, CountedLoop loop, IrLoopMemoryAccess access) {
    if (access.Instruction is IrLoad { IsDeviceRead: true }
        || access.Instruction is IrStore { IsPackedMode13Write: true } or IrStore { IsPackedPrivateWrite: true }
        || !access.AccessType.IsInteger || access.AccessType.Bits != 32
        || !TryInduction(loop, out Induction induction)
        || !TryAddress(loop, access, [induction], out var address)
        || address is not { Stride: 4, Constant: 0, Bytes: 4 })
      return null;
    return address.Root switch {
      IrGlobalVariable { HasConstantInitializer: false } global
        when global.ValueType.SameStorage(access.AccessType) && global.Count >= loop.Trips => global,
      IrAlloca slot when ReferenceEquals(slot.Parent, function.Entry)
        && slot.Allocated.SameStorage(access.AccessType) && slot.Count >= loop.Trips => slot,
      _ => null,
    };
  }

  private static bool IsWithinStorage(IrFunction fn, AffineAddress address, IReadOnlyList<Induction> domain) {
    var (type, count) = address.Root switch {
      IrAlloca slot when ReferenceEquals(slot.Parent, fn.Entry) => (slot.Allocated, slot.Count),
      IrGlobalVariable { HasConstantInitializer: false } global => (global.ValueType, global.Count),
      _ => (IrType.Void, 0),
    };
    if (IrAliasAnalysis.StorageBytes(type) is not { } elementBytes || count <= 0)
      return false;
    var size = (long)elementBytes * count;
    if (!TryRange(new(address.Strides, address.Constant), domain, out var lo, out var hi))
      return false;
    return lo >= 0 && address.Bytes <= size && hi <= size - address.Bytes;
  }

  private static bool HasReversedDependence(AffineAddress first, AffineAddress second,
      long firstTrips, long secondTrips, long firstOffset, long secondOffset) {
    // At fused ordinal t, both bodies keep their source order. Only pairs with firstOffset+i >
    // secondOffset+j were reordered. For equal strides, solve for d=j-i directly.
    // Fusion addresses come from single-level domains, so each has exactly one stride.
    var firstStride = first.Strides[0];
    var secondStride = second.Strides[0];
    var distanceLimit = firstOffset - secondOffset;
    if (firstTrips - 1 + distanceLimit <= 0)
      return false;
    if (firstStride == secondStride) {
      if (firstStride == 0)
        return RangesOverlap(first.Constant, first.Bytes, second.Constant, second.Bytes);
      for (var delta = 1 - first.Bytes; delta < second.Bytes; ++delta) {
        var difference = (Int128)first.Constant - second.Constant - delta;
        if (difference % firstStride != 0)
          continue;
        var distance = difference / firstStride;
        if (distance >= 1 - firstTrips && distance < secondTrips && distance < distanceLimit)
          return true;
      }
      return false;
    }

    // GCD/interval disproof over the larger domain is conservative for both actual domains.
    if (FindDistances(first, second, Math.Max(firstTrips, secondTrips)) is { Count: 0 })
      return false;
    if (secondTrips > 4096)
      return true;
    for (long j = 0; j < secondTrips; ++j) {
      var minimum = Math.Max(0, j - distanceLimit + 1);
      if (minimum >= firstTrips)
        continue;
      var secondStart = (Int128)second.Constant + (Int128)secondStride * j;
      for (var delta = 1 - first.Bytes; delta < second.Bytes; ++delta) {
        var difference = secondStart + delta - first.Constant;
        if (firstStride == 0) {
          if (difference == 0)
            return true;
          continue;
        }
        if (difference % firstStride == 0 && difference / firstStride >= minimum
            && difference / firstStride < firstTrips)
          return true;
      }
    }
    return false;
  }

  /// <summary>
  /// Analyzes a rectangular chain of counted loops with memory accesses confined to the innermost
  /// body. Unsupported shapes return an incomplete result; a non-counted outer header returns null.
  /// Directions compare iteration ordinals, not counter values.
  /// </summary>
  public static IrLoopNestDependenceInfo? AnalyzeNest(IrFunction fn, IrBasicBlock header) {
    ArgumentNullException.ThrowIfNull(fn);
    ArgumentNullException.ThrowIfNull(header);
    if (fn.HasErrorHandler || fn.HasInlineAsm || CountedLoop.Match(fn, header) is not { } outer)
      return null;

    var accesses = CollectAccesses(fn, outer);
    var headers = new List<IrBasicBlock>();
    var domain = new List<Induction>();
    var loops = new List<CountedLoop>();
    var dominators = IrDominators.Build(fn);
    var current = IrLoopAnalysis.Build(fn, dominators).Loops
      .FirstOrDefault(candidate => ReferenceEquals(candidate.Header, header));
    IrLoopNestDependenceInfo Unknown() => new(headers.ToArray(), domain.Select(d => d.Trips).ToArray(),
      accesses, [], false);

    CountedLoop? innermost = null;
    while (current is not null) {
      if (headers.Count == _MAX_NEST_DEPTH || CountedLoop.Match(fn, current.Header) is not { } loop
          || !loop.Region.SetEquals(current.Blocks) || !loop.RunsItsFullCount(fn)
          || !TryInduction(loop, out var induction))
        return Unknown();
      loops.Add(loop);
      headers.Add(loop.Header);
      domain.Add(induction);
      innermost = loop;
      if (current.SubLoops.Count == 0)
        break;
      if (current.SubLoops.Count != 1
          || !dominators!.Dominates(current.SubLoops[0].Header, loop.Latch))
        return Unknown();
      current = current.SubLoops[0];
    }

    if (innermost is null || !HasOnlyCountedBackedges(outer.Region, loops) || accesses.Any(access => access.Instruction.Parent is not { } parent
        || !innermost.Region.Contains(parent) || ReferenceEquals(parent, innermost.Header)))
      return Unknown();

    var trips = domain.Select(d => d.Trips).ToArray();
    var addresses = accesses.Select(access =>
      TryAddress(outer, access, domain, out var address) ? (AffineAddress?)address : null).ToArray();
    var found = new List<IrLoopDirectionDependence>();
    var complete = !HasUnknownMemoryEffect(outer);
    for (var i = 0; i < accesses.Count; ++i)
      for (var j = i; j < accesses.Count; ++j) {
        var first = accesses[i];
        var second = accesses[j];
        if (!first.Writes && !second.Writes
            || IrAliasAnalysis.Alias(first.Pointer, first.AccessType, second.Pointer, second.AccessType)
              == IrAliasResult.NoAlias)
          continue;
        if (addresses[i] is not { } a || addresses[j] is not { } b || !ReferenceEquals(a.Root, b.Root)) {
          complete = false;
          continue;
        }
        FindDirections(first, second, a, b, trips, found, ref complete);
      }
    return new(headers.ToArray(), trips, accesses, found, complete);
  }

  private static void FindDirections(IrLoopMemoryAccess first, IrLoopMemoryAccess second,
      AffineAddress a, AffineAddress b, long[] trips, List<IrLoopDirectionDependence> found, ref bool complete) {
    var directions = new IrDependenceDirection[trips.Length];
    var count = 1;
    for (var i = 0; i < trips.Length; ++i)
      count *= 3;
    for (var vector = 0; vector < count; ++vector) {
      var encoded = vector;
      for (var i = directions.Length - 1; i >= 0; --i) {
        directions[i] = (IrDependenceDirection)(encoded % 3);
        encoded /= 3;
      }
      var leading = directions.FirstOrDefault(d => d != IrDependenceDirection.Equal, IrDependenceDirection.Equal);
      if (ReferenceEquals(first, second) && leading != IrDependenceDirection.Less)
        continue;

      var overlap = IrAffineDependenceSolver.Test(a.Strides, b.Strides, a.Constant, b.Constant,
        a.Bytes, b.Bytes, trips, directions);
      if (overlap is null) {
        complete = false;
        continue;
      }
      if (!overlap.Value)
        continue;
      if (leading == IrDependenceDirection.Equal
          && !ReferenceEquals(first.Instruction.Parent, second.Instruction.Parent)) {
        complete = false;
        continue;
      }
      if (leading == IrDependenceDirection.Greater)
        found.Add(new(second, first, Kind(second, first), directions.Select(Reverse).ToArray()));
      else
        found.Add(new(first, second, Kind(first, second), directions.ToArray()));
    }
  }

  private static IrDependenceDirection Reverse(IrDependenceDirection direction) => direction switch {
    IrDependenceDirection.Less => IrDependenceDirection.Greater,
    IrDependenceDirection.Greater => IrDependenceDirection.Less,
    _ => IrDependenceDirection.Equal,
  };

  // Removing the recognized backedges must leave a DAG: irreducible or hidden cycles can
  // execute an access more than once for the same tuple of counted ordinals.
  private static bool HasOnlyCountedBackedges(HashSet<IrBasicBlock> region, IReadOnlyList<CountedLoop> loops) {
    var degrees = region.ToDictionary(block => block, _ => 0);
    IEnumerable<IrBasicBlock> Successors(IrBasicBlock block) => block.Successors.Where(next =>
      region.Contains(next) && !loops.Any(loop =>
        ReferenceEquals(loop.Latch, block) && ReferenceEquals(loop.Header, next)));
    foreach (var block in region)
      foreach (var successor in Successors(block))
        ++degrees[successor];
    var pending = new Queue<IrBasicBlock>(degrees.Where(pair => pair.Value == 0).Select(pair => pair.Key));
    var visited = 0;
    while (pending.TryDequeue(out var block)) {
      ++visited;
      foreach (var successor in Successors(block))
        if (--degrees[successor] == 0)
          pending.Enqueue(successor);
    }
    return visited == region.Count;
  }

  /// <summary>
  /// A software pipeline may move a read ahead of an earlier iteration's write only for
  /// independent, in-bounds ordinary near storage. The affine proof also prevents wrapped
  /// offsets from treating a distinct source object as disjoint when its access escapes it.
  /// </summary>
  internal static bool HasIndependentInBoundsWordAccesses(IrFunction fn, CountedLoop loop) {
    if (Analyze(fn, loop.Header) is not { IsComplete: true, HasLoopCarriedDependence: false } info
        || !TryInduction(loop, out var start, out var step))
      return false;
    IrValue? destination = null;
    var sources = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
    foreach (var access in info.Accesses) {
      if (!TryAddress(loop, access, start, step, out var address)
          || WordCapacity(address.Root, fn) is not > 0
          || address.Root.Type.IsFarPointer
          || address.Stride != address.Bytes
          || !TryRange(new Affine([address.Stride], address.Constant),
            [new Induction(loop.Counter, start, step, loop.Trips)], out var lo, out var hi)
          || lo < 0 || hi > long.MaxValue - address.Bytes
          || hi + address.Bytes is var end && (end > 2L * WordCapacity(address.Root, fn) || end > ushort.MaxValue + 1L))
        return false;
      if (access.Writes) {
        if (destination is not null)
          return false;
        destination = address.Root;
      } else
        sources.Add(address.Root);
    }
    return destination is not null && sources.Count > 0 && !sources.Contains(destination);
  }

  private static int WordCapacity(IrValue root, IrFunction fn) => root switch {
    IrGlobalVariable { HasConstantInitializer: false, ValueType: { IsInteger: true, Bits: 16 } } global
      => global.Count,
    IrAlloca { Allocated: { IsInteger: true, Bits: 16 } } local
      when ReferenceEquals(local.Parent, fn.Entry) => local.Count,
    _ => 0,
  };

  private static List<IrLoopMemoryAccess> CollectAccesses(IrFunction fn, CountedLoop loop) {
    var result = new List<IrLoopMemoryAccess>();
    foreach (var block in fn.Blocks)
      if (loop.Region.Contains(block))
        foreach (var instruction in block.Instructions)
          switch (instruction) {
            case IrLoad load:
              result.Add(new(load, load.Pointer, load.Type, false));
              break;
            case IrStore store:
              result.Add(new(store, store.Pointer, store.Value.Type, true));
              break;
          }
    return result;
  }

  private static bool HasUnknownMemoryEffect(CountedLoop loop) {
    foreach (var block in loop.Region)
      foreach (var instruction in block.Instructions)
        if (instruction is IrLoad { IsDeviceRead: true } or IrStore { IsPackedMode13Write: true }
            || (instruction is not (IrLoad or IrStore) && IrEffects.ForInstruction(instruction).MayAccessMemory))
          return true;
    return false;
  }

  /// <summary>The single counted-loop induction as its signed start and step.</summary>
  internal static bool TryInduction(CountedLoop loop, out long start, out long step) {
    start = step = 0;
    if (!TryInduction(loop, out Induction induction))
      return false;
    start = induction.Start;
    step = induction.Step;
    return true;
  }

  private static bool TryInduction(CountedLoop loop, out Induction induction) {
    induction = default;
    if (!loop.Counter.Type.IsInteger || !loop.Counter.Type.Signed
        || !loop.TryConstantProgression(out var initial, out var increment))
      return false;
    var start = Signed(initial);
    var step = Signed(increment);
    induction = new(loop.Counter, start, step, loop.Trips);
    return step != 0 && Fits(new([step], start), loop.Counter.Type, [induction]);
  }

  // Consumers of a contiguous slice also need its exact first byte and stable storage root.
  internal static bool TryGetContiguousSlice(CountedLoop loop, IrLoopMemoryAccess access,
      out IrValue root, out long firstByte) {
    root = null!;
    firstByte = 0;
    if (!TryInduction(loop, out var induction)
        || !TryAddress(loop, access, [induction], out var address)
        || address.Strides[0] != address.Bytes)
      return false;
    root = address.Root;
    firstByte = address.Constant;
    return true;
  }

  /// <summary>A single-loop affine byte address over the induction from <see cref="TryInduction(CountedLoop, out long, out long)"/>.</summary>
  internal static bool TryAddress(CountedLoop loop, IrLoopMemoryAccess access, long start, long step,
      out AffineAddress address)
    => TryAddress(loop, access, [new Induction(loop.Counter, start, step, loop.Trips)], out address);

  private static bool TryAddress(CountedLoop loop, IrLoopMemoryAccess access, IReadOnlyList<Induction> domain,
      out AffineAddress address) {
    address = default;
    if (IrAliasAnalysis.StorageBytes(access.AccessType) is not { } bytes || bytes <= 0)
      return false;

    var root = access.Pointer;
    var total = new Affine(new long[domain.Count], 0);
    while (root is IrGep gep) {
      if (!TryAffine(gep.ByteOffset, domain, _MAX_AFFINE_DEPTH, out var displacement))
        return false;
      if (gep.ElementType is { } elementType) {
        if (IrAliasAnalysis.StorageBytes(elementType) is not { } elementBytes
            || !TryScale(displacement, elementBytes, out displacement))
          return false;
      }
      if (!TryAdd(total, displacement, out total))
        return false;
      root = gep.BasePtr;
    }

    // One SSA pointer defined outside the loop is one stable base value. An instruction defined in
    // the loop executes once per iteration and may therefore answer a different pointer each time.
    if (root is IrInstruction definition && definition.Parent is { } parent && loop.Region.Contains(parent))
      return false;

    // Byte offsets and the final accessed byte must fit the mathematical offset domain.
    if (!TryRange(total, domain, out _, out var maximum) || maximum > long.MaxValue - (bytes - 1L))
      return false;
    address = new(root, total.Strides, total.Constant, bytes);
    return true;
  }

  private static bool TryAffine(IrValue value, IReadOnlyList<Induction> domain, int depth, out Affine affine) {
    affine = default;
    if (depth <= 0 || !value.Type.IsInteger || !value.Type.Signed)
      return false;

    for (var i = 0; i < domain.Count; ++i)
      if (ReferenceEquals(value, domain[i].Counter)) {
        var strides = new long[domain.Count];
        strides[i] = domain[i].Step;
        affine = new(strides, domain[i].Start);
        return Fits(affine, value.Type, domain);
      }

    if (value is IrConstantInt constant) {
      affine = new(new long[domain.Count], Signed(constant));
      return Fits(affine, value.Type, domain);
    }

    if (value is IrCast cast) {
      if (!TryAffine(cast.Value, domain, depth - 1, out var source))
        return false;
      switch (cast.Op) {
        case IrCastOp.SExt when cast.Value.Type.Signed:
          affine = source;
          return Fits(affine, cast.Type, domain);
        case IrCastOp.Trunc when cast.Type.Signed && Fits(source, cast.Type, domain):
          affine = source;                         // the truncation provably changes no bit
          return true;
        default:
          return false;
      }
    }

    if (value is not IrBinary binary
        || !TryAffine(binary.Lhs, domain, depth - 1, out var left)
        || !TryAffine(binary.Rhs, domain, depth - 1, out var right))
      return false;

    switch (binary.Op) {
      case IrBinaryOp.Add:
        if (!TryAdd(left, right, out affine))
          return false;
        break;
      case IrBinaryOp.Sub:
        if (!TrySubtract(left, right, out affine))
          return false;
        break;
      case IrBinaryOp.Mul when left.IsConstant:
        if (!TryScale(right, left.Constant, out affine))
          return false;
        break;
      case IrBinaryOp.Mul when right.IsConstant:
        if (!TryScale(left, right.Constant, out affine))
          return false;
        break;
      case IrBinaryOp.Shl when right.IsConstant && right.Constant is >= 0 and <= 62
          && right.Constant < binary.Type.Bits:
        if (!TryScale(left, 1L << (int)right.Constant, out affine))
          return false;
        break;
      default:
        return false;                              // non-affine or interpretation-changing operation
    }

    return Fits(affine, binary.Type, domain);
  }

  /// <summary>Exact finite distance sets, with nearest witnesses for overlapping invariant accesses.</summary>
  private static HashSet<long>? FindDistances(AffineAddress first, AffineAddress second, long trips) {
    var a = first.Strides[0];
    var b = second.Strides[0];
    if (a == 0 && b == 0) {
      if (!RangesOverlap(first.Constant, first.Bytes, second.Constant, second.Bytes))
        return [];
      return trips > 1 ? [0, -1, 1] : [0];
    }
    return IrAffineDependenceSolver.FindDistances(a, b, first.Constant, second.Constant,
      first.Bytes, second.Bytes, trips);
  }

  private static void AddDependence(HashSet<IrLoopDependence> found,
      IrLoopMemoryAccess first, IrLoopMemoryAccess second, long distance, ref bool complete) {
    if (ReferenceEquals(first, second)) {
      if (distance == 0 || !first.Writes)
        return;
      found.Add(new(first, first, IrDependenceKind.Output, IrDependenceDirection.Less, Math.Abs(distance)));
      return;
    }

    if (distance == 0) {
      if (!ReferenceEquals(first.Instruction.Parent, second.Instruction.Parent)) {
        // Address equality is known, but path-sensitive statement order is not. Do not invent a
        // source/sink direction for two different blocks.
        complete = false;
        return;
      }
      found.Add(new(first, second, Kind(first, second), IrDependenceDirection.Equal, 0));
      return;
    }

    if (distance > 0)
      found.Add(new(first, second, Kind(first, second), IrDependenceDirection.Less, distance));
    else
      found.Add(new(second, first, Kind(second, first), IrDependenceDirection.Less, -distance));
  }

  private static IrDependenceKind Kind(IrLoopMemoryAccess source, IrLoopMemoryAccess sink) =>
    (source.Writes, sink.Writes) switch {
      (true, false) => IrDependenceKind.Flow,
      (false, true) => IrDependenceKind.Anti,
      (true, true) => IrDependenceKind.Output,
      _ => throw new InvalidOperationException("read/read pairs are not memory-order dependences"),
    };

  private static bool RangesOverlap(long firstStart, int firstBytes, long secondStart, int secondBytes)
    => (Int128)firstStart < (Int128)secondStart + secondBytes
       && (Int128)secondStart < (Int128)firstStart + firstBytes;

  private static bool Fits(Affine affine, IrType type, IReadOnlyList<Induction> domain) {
    if (!type.IsInteger || !type.Signed || !TryRange(affine, domain, out var lo, out var hi))
      return false;
    var allowed = ValueRange.OfType(type);
    return lo >= allowed.Lo && hi <= allowed.Hi;
  }

  private static bool TryRange(Affine affine, IReadOnlyList<Induction> domain, out long lo, out long hi) {
    lo = hi = affine.Constant;
    try {
      for (var i = 0; i < domain.Count; ++i) {
        var extent = checked(affine.Strides[i] * (domain[i].Trips - 1));
        lo = checked(lo + Math.Min(0, extent));
        hi = checked(hi + Math.Max(0, extent));
      }
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TryAdd(Affine left, Affine right, out Affine result) {
    result = default;
    try {
      var strides = new long[left.Strides.Length];
      for (var i = 0; i < strides.Length; ++i)
        strides[i] = checked(left.Strides[i] + right.Strides[i]);
      result = new(strides, checked(left.Constant + right.Constant));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TrySubtract(Affine left, Affine right, out Affine result) {
    result = default;
    try {
      var strides = new long[left.Strides.Length];
      for (var i = 0; i < strides.Length; ++i)
        strides[i] = checked(left.Strides[i] - right.Strides[i]);
      result = new(strides, checked(left.Constant - right.Constant));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TryScale(Affine value, long factor, out Affine result) {
    result = default;
    try {
      var strides = new long[value.Strides.Length];
      for (var i = 0; i < strides.Length; ++i)
        strides[i] = checked(value.Strides[i] * factor);
      result = new(strides, checked(value.Constant * factor));
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static long Signed(IrConstantInt constant) {
    if (constant.Type.Bits >= 64)
      return constant.Value;
    var bits = constant.Type.Bits;
    var pattern = constant.ZeroExtended;
    var sign = 1UL << (bits - 1);
    return unchecked((long)((pattern ^ sign) - sign));
  }
}
