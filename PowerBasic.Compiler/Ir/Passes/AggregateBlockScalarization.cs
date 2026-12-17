using PowerBasic.Compiler.Ir.Analysis;
using static PowerBasic.Compiler.Ir.Analysis.AggregateRegionAnalysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Decomposes fixed-size whole-record copies and equality tests into scalar memory operations when
/// the surrounding typed accesses prove a complete, independent byte partition of the record, or
/// when a local copy destination proves that the omitted bytes can never be observed.
///
/// <para>
/// Whole UDT assignment and BYVAL lowering deliberately use <c>llvm.memcpy</c>, and UDT equality uses
/// <c>rt_mem_compare</c>, because those operations preserve the record's observable bytes without
/// inventing field semantics. That conservative representation also makes an otherwise non-escaping
/// record look escaped to <see cref="ScalarReplaceAggregates"/>. This pass removes that barrier only
/// when ordinary field accesses prove the scalar regions needed to preserve every observable byte.
/// </para>
///
/// <para>
/// The complete-layout proof is deliberately stricter than "these fields look useful". Regions must
/// cover the whole copied/compared extent without unproven gaps or overlap, every region must have one storage
/// type, and every other use of a local backing allocation must be either a typed scalar access or
/// another exact whole-object copy/comparison. A copy gets one additional conservative path: when its
/// destination does not escape, bytes not read before an overwrite on any CFG path are unobservable
/// and need not keep the block copy alive. Exact whole-object readers observe every byte, so a
/// reachable reader requires a complete layout for any bytes it might see. Small declared padding
/// gaps and unobserved independent numeric storage can be preserved as byte regions. Unproven gaps, UNION type-punning,
/// dynamic offsets, unproven derived addresses, pointer-width fields and escapes otherwise keep the original
/// byte operation.
/// </para>
///
/// <para>
/// Equality remains byte equality. Integer field equality already is bit equality. IEEE floating
/// regions are reinterpreted as same-width integers before comparison, so signed zero and NaN payload
/// bits remain observable exactly as they were to <c>rt_mem_compare</c>; no numeric <c>fcmp</c> enters
/// this path. EXTENDED and MBF instead use raw byte loads, including for whole-record copies;
/// they never require a floating conversion or an unsupported wide integer carrier.
/// </para>
/// </summary>
public static class AggregateBlockScalarization {

  private const string _MEMCPY = "llvm.memcpy.p0.p0.i32";
  private const string _MEM_COMPARE = "rt_mem_compare";
  private const int _MAX_RAW_GAP_BYTES = 16;

  /// <summary>Scalarizes qualifying block operations; returns the number of calls removed.</summary>
  public static int Run(IrFunction fn) {
    if (fn.HasErrorHandler || fn.HasInlineAsm)
      return 0;

    var changes = 0;
    foreach (var call in fn.AllInstructions.OfType<IrCall>().ToList()) {
      if (TryFoldSelfEquality(call) || TryScalarizeCopy(call) || TryScalarizeEquality(call))
        ++changes;
    }
    return changes;
  }

  private static bool TryScalarizeCopy(IrCall call) {
    if (call.Callee is not IrFunction { Name: _MEMCPY, IsDeclaration: true } || call.ArgCount != 4)
      return false;
    var args = call.Args.ToArray();
    if (args[2] is not IrConstantInt { Value: > 0 and <= int.MaxValue } sizeConstant
        || args[3] is not IrConstantInt { Value: 0 })
      return false;                                  // dynamic-size or volatile copy

    var bytes = (int)sizeConstant.Value;
    var destination = args[0];
    var source = args[1];
    // O0215: unlike scalar replacement, an identical-address copy needs no field layout.
    // Keep ownership-sensitive copies and opaque/segmented addresses; a common base alone proves nothing.
    if (SameStableAddress(destination, source)) {
      if (call.PreserveSelfCopy)
        return false;
      call.EraseFromParent();
      return true;
    }

    if (destination is not IrAlloca destinationAlloca
        || destinationAlloca.Allocated != IrType.I8 || destinationAlloca.Count != bytes)
      return false;                                  // only a whole local packed record can be scalarized

    if (source is not IrAlloca and not IrArgument)
      return false;                                  // keep address arithmetic / globals / unknown storage conservative
    if (source is IrAlloca sourceAlloca
        && (sourceAlloca.Allocated != IrType.I8 || sourceAlloca.Count != bytes))
      return false;

    if (!TryObservableDestinationLayout(destinationAlloca, source as IrAlloca, call, out var layout)
        && !TryCompleteLayout(bytes, destinationAlloca, source as IrAlloca, out layout))
      return false;

    var block = call.Parent;
    if (block is null)
      return false;
    var at = IndexOf(block, call);
    if (at < 0)
      return false;

    // Load every source region before writing any destination region. Besides preserving memcpy's
    // ordinary whole-copy snapshot, this is essential for the dead-field path: fields that survive
    // are sampled exactly where the original copy happened rather than at their later use sites.
    var values = new List<(Region Region, IrValue Value)>(layout.Count);
    foreach (var region in layout.SelectMany(TransferRegions)) {
      var sourceAddress = InsertAddress(block, ref at, source, region.Offset);
      var value = block.InsertAt(at++, new IrLoad(region.Type, sourceAddress));
      values.Add((region, value));
    }
    foreach (var (region, value) in values) {
      var destinationAddress = InsertAddress(block, ref at, destination, region.Offset);
      block.InsertAt(at++, new IrStore(value, destinationAddress));
    }

    call.EraseFromParent();
    return true;
  }

  private static bool SameStableAddress(IrValue destination, IrValue source) {
    // The dedicated far-heap address space denotes ordinary array storage, not a mapped
    // EMS window or an explicit segment:offset address. An identical SSA value suffices there.
    if (ReferenceEquals(destination, source) && destination.Type.IsFarPointer)
      return true;

    var identities = new IrPointerIdentityAnalysis();
    if (identities.TryResolve(destination) is not { } target)
      return false;
    if (ReferenceEquals(destination, source))
      return true;                                  // identical SSA address, even with a variable displacement
    return identities.TryResolve(source) is { } origin
      && ReferenceEquals(target.Root, origin.Root)
      && target.ByteOffset is { } offset && origin.ByteOffset == offset;
  }

  /// <summary>
  /// A non-escaping destination exposes a copied region only if some CFG path reads the value before
  /// overwriting it. Exact whole-object readers expose every byte, including gaps in the typed layout.
  /// </summary>
  private static bool TryObservableDestinationLayout(
      IrAlloca destination, IrAlloca? source, IrCall copy, out List<Region> layout) {
    layout = [];
    if (!TryDescribe(destination, call => IsExactWholeObjectCall(call, destination), out var accesses, out _))
      return false;
    var block = copy.Parent;
    if (block is null)
      return false;
    var at = IndexOf(block, copy);
    if (at < 0)
      return false;

    var regionsByInstruction = accesses.ToDictionary(access => access.Instruction, access => access.Region);
    var wholeCalls = destination.Users.OfType<IrCall>().Distinct()
      .ToDictionary(call => call, call => IsOverwritingCopy(call, destination));
    layout = GetRegions(accesses);

    // A null region represents any untyped byte in a gap: typed stores never kill it.
    // If a whole reader can observe such bytes, recover a complete compatible layout or decline.
    if (wholeCalls.ContainsValue(false)
        && IsReadBeforeOverwrite(null, block, at + 1, regionsByInstruction, wholeCalls)
        && !TryCompleteLayout(destination.Count, destination, source, out layout))
      return false;

    layout = layout.Where(region =>
      IsReadBeforeOverwrite(region, block, at + 1, regionsByInstruction, wholeCalls)).ToList();
    return true;
  }

  private static bool IsReadBeforeOverwrite(
      Region? region, IrBasicBlock start, int at, IReadOnlyDictionary<IrInstruction, Region> regionsByInstruction,
      IReadOnlyDictionary<IrCall, bool> wholeCalls) {
    // Each work item denotes a point reached with the original copied value still intact.
    // The initial suffix is distinct from a later visit to the same block through a backedge.
    var pending = new Stack<(IrBasicBlock Block, int At)>();
    var visited = new HashSet<(IrBasicBlock Block, int At)>();
    pending.Push((start, at));
    while (pending.TryPop(out var point)) {
      if (!visited.Add(point))
        continue;

      var overwritten = false;
      for (var i = point.At; i < point.Block.Instructions.Count; ++i) {
        var instruction = point.Block.Instructions[i];
        if (instruction is IrCall call && wholeCalls.TryGetValue(call, out var writes)) {
          if (!writes)
            return true;
          overwritten = true;
          break;
        }

        if (!regionsByInstruction.TryGetValue(instruction, out var access) || access != region)
          continue;
        if (instruction is IrLoad)
          return true;
        overwritten = true;
        break;
      }

      if (!overwritten)
        foreach (var successor in point.Block.Successors)
          pending.Push((successor, 0));
    }
    return false;
  }

  private static bool IsOverwritingCopy(IrCall call, IrAlloca destination) {
    if (call.Callee is not IrFunction { Name: _MEMCPY } || !IsExactWholeObjectCall(call, destination))
      return false;
    var args = call.Args.ToArray();
    return ReferenceEquals(args[0], destination) && !ReferenceEquals(args[1], destination);
  }

  /// <summary>O0216: identical record storage compares equal, including floating-point bit patterns.</summary>
  private static bool TryFoldSelfEquality(IrCall call) {
    if (!call.IsStringFreeUdtComparison || call.Callee is not IrFunction { Name: _MEM_COMPARE }
        || call.ArgCount != 3 || call.Type != IrType.I32)
      return false;
    var args = call.Args.ToArray();
    if (args[2] is not IrConstantInt { Value: > 0 and <= int.MaxValue }
        || !SameRecordAddress(args[0], args[1]))
      return false;
    // Leave address-producing instructions in place: calls and checks still execute.
    // The usual constant simplifier converts the zero result to signed BASIC truth.
    call.ReplaceAllUsesWith(new IrConstantInt(call.Type, 0));
    call.EraseFromParent();
    return true;
  }

  private static bool SameRecordAddress(IrValue left, IrValue right) {
    if (left.Type != IrType.Ptr || right.Type != IrType.Ptr || left is IrFarPtr || right is IrFarPtr)
      return false; // do not fold comparisons of externally mapped or far storage
    if (ReferenceEquals(left, right))
      return true;
    return left is IrGep a && right is IrGep b && a.ElementType == b.ElementType
      && a.ByteOffset is IrConstantInt x && b.ByteOffset is IrConstantInt y
      && x.Type == y.Type && x.ZeroExtended == y.ZeroExtended
      && SameRecordAddress(a.BasePtr, b.BasePtr);
  }

  private static bool TryScalarizeEquality(IrCall call) {
    if (call.Callee is not IrFunction { Name: _MEM_COMPARE } || call.ArgCount != 3)
      return false;
    var args = call.Args.ToArray();
    if (args[2] is not IrConstantInt { Value: > 0 and <= int.MaxValue } sizeConstant)
      return false;
    if (call.Users.Count == 0 || !call.Users.All(IsZeroEqualityTest))
      return false;                                  // ordering users still need the three-way memcmp result

    var bytes = (int)sizeConstant.Value;
    var left = args[0];
    var right = args[1];
    if (!IsComparablePointer(left, bytes) || !IsComparablePointer(right, bytes))
      return false;
    var leftAlloca = left as IrAlloca;
    var rightAlloca = right as IrAlloca;
    if (leftAlloca is null && rightAlloca is null)
      return false;                                  // no local observations from which to recover a layout
    if (!TryCompleteLayout(bytes, leftAlloca, rightAlloca, out var layout))
      return false;
    if (layout.Any(region => RawEqualityType(region.Type) is null && !UsesRawBytes(region.Type)))
      return false;                                  // unrecognized storage encoding

    var block = call.Parent;
    if (block is null)
      return false;
    var at = IndexOf(block, call);
    if (at < 0)
      return false;

    IrValue? allEqual = null;
    foreach (var region in layout.SelectMany(TransferRegions)) {
      var leftAddress = InsertAddress(block, ref at, left, region.Offset);
      var leftValue = block.InsertAt(at++, new IrLoad(region.Type, leftAddress));
      var rightAddress = InsertAddress(block, ref at, right, region.Offset);
      var rightValue = block.InsertAt(at++, new IrLoad(region.Type, rightAddress));
      var rawType = RawEqualityType(region.Type)!;
      var leftBits = ToRawEqualityValue(block, ref at, leftValue, rawType);
      var rightBits = ToRawEqualityValue(block, ref at, rightValue, rawType);
      var equal = block.InsertAt(at++, new IrCmp(IrCmpPred.Eq, leftBits, rightBits));
      allEqual = allEqual is null
        ? equal
        : block.InsertAt(at++, new IrBinary(IrBinaryOp.And, allEqual, equal));
    }

    if (allEqual is null)
      return false;

    IrValue? notEqual = null;
    foreach (var user in call.Users.ToList()) {
      var cmp = (IrCmp)user;
      var replacement = cmp.Pred == IrCmpPred.Eq
        ? allEqual
        : notEqual ??= block.InsertAt(at++, new IrBinary(IrBinaryOp.Xor, allEqual, new IrConstantInt(IrType.I1, 1)));
      cmp.ReplaceAllUsesWith(replacement);
      cmp.EraseFromParent();
    }
    call.EraseFromParent();
    return true;
  }

  // A raw byte view avoids both the x87's numeric load/store path and MBF conversion. In particular,
  // there is no portable i80 carrier across the native and C back ends. The later aggregate proof
  // will retain storage if these byte accesses overlap existing typed views.
  private static bool UsesRawBytes(IrType type)
    => type == IrType.F80 || type.IsMbf && type.Bits is 32 or 64;

  private static IEnumerable<Region> TransferRegions(Region region) {
    if (!UsesRawBytes(region.Type)) {
      yield return region;
      yield break;
    }
    for (var offset = region.Offset; offset < region.End; ++offset)
      yield return new(offset, IrType.U8, 1);
  }

  private static IrType? RawEqualityType(IrType type) => type.Kind switch {
    IrTypeKind.Int => type,
    IrTypeKind.Float when type.IsIeeeFloat && type.Bits is 32 or 64 => IrType.Integer(type.Bits, signed: false),
    _ => null,
  };

  private static IrValue ToRawEqualityValue(IrBasicBlock block, ref int at, IrValue value, IrType rawType)
    => value.Type.Kind == IrTypeKind.Int
      ? value
      : block.InsertAt(at++, new IrCast(IrCastOp.BitCast, value, rawType));

  private static bool IsComparablePointer(IrValue pointer, int bytes) => pointer switch {
    IrAlloca { Allocated: var allocated, Count: var count } => allocated == IrType.I8 && count == bytes,
    IrArgument => true,
    _ => false,
  };

  private static bool IsZeroEqualityTest(IrInstruction user)
    => user is IrCmp { Pred: IrCmpPred.Eq or IrCmpPred.Ne } cmp
       && (cmp.Lhs is IrConstantInt { Value: 0 } || cmp.Rhs is IrConstantInt { Value: 0 });

  /// <summary>
  /// Merges the typed observations of up to two local records into one exact byte layout. A record may
  /// contribute no fields itself (a BYVAL source parameter, for example); the other side can prove the
  /// layout for both because the block operation already establishes that exactly <paramref name="bytes"/>
  /// bytes are transferred/compared.
  /// </summary>
  private static bool TryCompleteLayout(int bytes, IrAlloca? first, IrAlloca? second, out List<Region> layout) {
    layout = [];
    var allocas = new List<IrAlloca>(2);
    if (first is not null)
      allocas.Add(first);
    if (second is not null && !allocas.Any(existing => ReferenceEquals(existing, second)))
      allocas.Add(second);

    foreach (var alloca in allocas) {
      if (!TryObservedRegions(alloca, out var observed))
        return false;
      layout.AddRange(observed);
    }

    var distinct = layout.Distinct().OrderBy(region => region.Offset).ThenBy(region => region.End).ToList();
    if (allocas.Count == 0)
      return false;

    var complete = new List<Region>();
    var rawGapBytes = 0;
    long cursor = 0;
    foreach (var region in distinct) {
      if (region.Offset < cursor || region.End > bytes || !AddMissingBytes(cursor, region.Offset))
        return false;                                // unproven gap, overlap, or out of bounds
      complete.Add(region);
      cursor = region.End;
    }
    if (!AddMissingBytes(cursor, bytes))
      return false;

    layout = complete;
    return true;

    bool AddMissingBytes(long start, long end) {
      if (start == end)
        return true;
      if (end < start || end - start > _MAX_RAW_GAP_BYTES - rawGapBytes
          || !allocas.All(alloca => CoversMissingBytes(alloca, start, end)))
        return false;
      rawGapBytes += (int)(end - start);
      for (var offset = start; offset < end; ++offset)
        complete.Add(new(offset, IrType.U8, 1));
      return true;
    }
  }

  private static bool CoversMissingBytes(IrAlloca alloca, long start, long end) {
    var cursor = start;
    foreach (var range in alloca.AggregatePadding.Concat(alloca.AggregateScalarBytes)
        .OrderBy(range => range.Start)) {
      if (range.End <= cursor)
        continue;
      if (range.Start > cursor)
        return false;
      cursor = range.End;
      if (cursor >= end)
        return true;
    }
    return false;
  }

  private static bool TryObservedRegions(IrAlloca alloca, out List<Region> regions) {
    regions = [];
    if (!TryDescribe(alloca, call => IsExactWholeObjectCall(call, alloca), out var accesses, out _))
      return false;
    regions = GetRegions(accesses);
    return true;
  }

  private static bool IsExactWholeObjectCall(IrCall call, IrAlloca alloca) {
    var args = call.Args.ToArray();
    return call.Callee switch {
      IrFunction { Name: _MEMCPY } when args.Length == 4
        => (ReferenceEquals(args[0], alloca) || ReferenceEquals(args[1], alloca))
           && args[2] is IrConstantInt { Value: var bytes } && bytes == alloca.Count
           && args[3] is IrConstantInt { Value: 0 },
      IrFunction { Name: _MEM_COMPARE } when args.Length == 3
        => (ReferenceEquals(args[0], alloca) || ReferenceEquals(args[1], alloca))
           && args[2] is IrConstantInt { Value: var bytes } && bytes == alloca.Count,
      _ => false,
    };
  }

  private static IrValue InsertAddress(IrBasicBlock block, ref int at, IrValue basePointer, long offset)
    => offset == 0
      ? basePointer
      : block.InsertAt(at++, new IrGep(basePointer, new IrConstantInt(IrType.I32, offset)));

  private static int IndexOf(IrBasicBlock block, IrInstruction instruction) {
    for (var i = 0; i < block.Instructions.Count; ++i)
      if (ReferenceEquals(block.Instructions[i], instruction))
        return i;
    return -1;
  }
}
