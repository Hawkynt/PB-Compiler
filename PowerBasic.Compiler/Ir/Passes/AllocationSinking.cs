using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Sinks owned allocation lifetimes into single-execution conditional regions. The allocation
/// must dominate its original cleanup; the cleanup must post-dominate the allocation. Any path
/// crossed by the move or bypassing the allocation is restricted to non-trapping scalar work.
/// </summary>
public static class AllocationSinking {

  private const string _FREE = "rt_str_free";

  /// <summary>Sinks qualifying allocations; returns the number moved.</summary>
  public static int Run(IrFunction fn) {
    ArgumentNullException.ThrowIfNull(fn);
    if (fn.Entry is null || fn.HasErrorHandler || fn.HasInlineAsm
        || !fn.AllInstructions.OfType<IrCall>().Any(call => ReleaseName(call) is not null)
        || HasHeapObserver(fn) || !HasBoundedHeapDemand(fn))
      return 0;

    var changed = 0;
    bool progress;
    do {
      var dominators = IrDominators.Build(fn)!;
      var postDominators = IrPostDominators.Build(fn)!;
      var addressTaken = fn.AddressTakenBlocks();
      progress = false;
      foreach (var source in dominators.ReversePostorder) {
        foreach (var allocation in source.Instructions.OfType<IrCall>().Reverse().ToArray()) {
          if (!TrySink(source, allocation, dominators, postDominators, addressTaken))
            continue;
          ++changed;
          progress = true;
          break;
        }
        if (progress)
          break; // ownership, placement and possibly the CFG changed
      }
    } while (progress);

    if (changed != 0 && fn.Module is { } module)
      module.HasSunkAllocations = true;
    return changed;
  }

  private static bool TrySink(IrBasicBlock source, IrCall allocation, IrDominators dom,
      IrPostDominators postDom, HashSet<IrBasicBlock> addressTaken) {
    var releaseName = ReleaseName(allocation);
    if (releaseName is null)
      return false;
    var isArray = releaseName != _FREE;
    if (isArray ? allocation.Type != IrType.Ptr && allocation.Type != IrType.FarPtr
                : allocation.Type != IrType.Ptr)
      return false;
    IrValue? consumedInput = null;
    var consumedOperand = ConsumedOperand(allocation);
    if (consumedOperand != 0 && allocation.GetOperand(consumedOperand) is not IrNullPtr) {
      consumedInput = allocation.GetOperand(consumedOperand);
      if (!IsUniqueOwnedInput(consumedInput))
        return false;
    }

    var users = allocation.Users.Distinct().ToArray();
    var releases = users.OfType<IrCall>().Where(call => IsRelease(call, allocation, releaseName)).ToArray();
    if (releases.Length != 1)
      return false;
    var free = releases[0];
    if (free.Parent is not { } merge || ReferenceEquals(source, merge)
        || !dom.Dominates(source, merge) || !postDom.PostDominates(merge, source)
        || !ReferenceEquals(merge.Instructions.FirstOrDefault(i => i is not IrPhi), free)
        || !source.Instructions.SkipWhile(i => !ReferenceEquals(i, allocation)).Skip(1).All(IsTransparent))
      return false;
    if (!TryBuildRegion(source, merge, dom, addressTaken, out var region))
      return false;

    var readers = new HashSet<IrInstruction>();
    if (!CollectReaders(allocation, free, isArray, readers) || readers.Count == 0)
      return false;
    // All transitive readers must execute before cleanup. Only the original handle's
    // uses constrain its SSA definition: a phi reads it on the specific incoming
    // edge, and its own SSA value can subsequently be read at a mixed join.
    if (readers.Any(reader => reader.Parent is not { } block || !region.Contains(block)
                              || ReferenceEquals(block, merge)))
      return false;
    var useBlocks = isArray
      ? readers.Select(reader => reader.Parent).Distinct().ToArray()
      : readers.Where(reader => reader is not IrPhi && reader.Operands.Contains(allocation))
        .Select(reader => reader.Parent)
        .Concat(readers.OfType<IrPhi>().SelectMany(phi => phi.IncomingBlocks
          .Where(pred => ReferenceEquals(phi.IncomingFrom(pred), allocation)))).Distinct().ToArray();
    if (useBlocks.Length == 0 || useBlocks.Any(block => block is null || !region.Contains(block)
                                                       || ReferenceEquals(block, merge)))
      return false;

    // Reverse dominator RPO considers a descendant before its ancestors. If the deepest
    // common dominator would cross a barrier, a less ambitious destination may still work.
    foreach (var destination in region.AsEnumerable().Reverse()) {
      if (ReferenceEquals(destination, source) || ReferenceEquals(destination, merge)
          || postDom.PostDominates(destination, source)
          || useBlocks.Any(block => !dom.Dominates(destination, block!)))
        continue;
      if (!CanMove(region, source, merge, destination, dom, isArray, readers))
        continue;

      if (isArray) {
        MoveArray(source, allocation, free, destination, merge, region, dom);
        return true;
      }
      var exits = FindCleanupExits(region, destination, merge, dom);
      var cleanupBlocks = consumedInput is null && exits.Length == 1
        && readers.All(reader => dom.Dominates(destination, reader.Parent!)) ? exits : [];
      Move(source, allocation, free, destination, merge, cleanupBlocks, region, consumedInput);
      return true;
    }

    return false;
  }

  /// <summary>
  /// Collects the complete source-to-cleanup region, in topological order. Rejecting outside
  /// entries, address-taken blocks and cycles also rejects destinations that could be entered
  /// again without re-executing the original allocation.
  /// </summary>
  private static bool TryBuildRegion(IrBasicBlock source, IrBasicBlock merge, IrDominators dom,
      HashSet<IrBasicBlock> addressTaken, out List<IrBasicBlock> ordered) {
    ordered = [];
    var region = new HashSet<IrBasicBlock>();
    var pending = new Stack<IrBasicBlock>();
    pending.Push(source);
    while (pending.TryPop(out var block)) {
      if (!region.Add(block))
        continue;
      if (!dom.Dominates(source, block) || addressTaken.Contains(block))
        return false;
      if (ReferenceEquals(block, merge))
        continue;
      if (block.IsSourceEmptyLoopHeader || block.Terminator is not (IrBr or IrCondBr or IrSwitch))
        return false;
      foreach (var successor in block.Successors)
        pending.Push(successor);
    }

    if (!region.Contains(merge))
      return false;
    var indegree = new Dictionary<IrBasicBlock, int>();
    foreach (var block in region) {
      if (!ReferenceEquals(block, source) && block.Predecessors.Any(pred => !region.Contains(pred)))
        return false;
      // The cleanup ends the region; its outgoing edges do not participate in the sort.
      indegree[block] = block.Predecessors.Count(pred => region.Contains(pred) && !ReferenceEquals(pred, merge));
      if (!ReferenceEquals(block, source) && block.Predecessors.Contains(merge))
        return false;
    }

    if (indegree[source] != 0)
      return false;
    var ready = new Queue<IrBasicBlock>();
    ready.Enqueue(source);
    while (ready.TryDequeue(out var block)) {
      ordered.Add(block);
      if (ReferenceEquals(block, merge))
        continue;
      foreach (var successor in block.Successors.Distinct())
        if (--indegree[successor] == 0)
          ready.Enqueue(successor);
    }
    return ordered.Count == region.Count && ReferenceEquals(ordered[^1], merge);
  }

  private static bool CanMove(List<IrBasicBlock> region, IrBasicBlock source, IrBasicBlock merge,
      IrBasicBlock destination, IrDominators dom, bool isArray, HashSet<IrInstruction> readers) {
    foreach (var block in region) {
      if (ReferenceEquals(block, source) || ReferenceEquals(block, merge))
        continue;
      if (!dom.Dominates(destination, block)) {
        if (!block.Instructions.All(instruction => IsTransparent(instruction)
              || (!isArray && readers.Contains(instruction) && IsBorrowedPhiRead(instruction))))
          return false;
      } else if (isArray && block.Instructions.Any(i => !IsTransparent(i) && !readers.Contains(i)))
        return false; // a DOS bump allocation must still be topmost at release
    }
    return true;
  }

  private static IrBasicBlock[] FindCleanupExits(List<IrBasicBlock> region, IrBasicBlock destination,
      IrBasicBlock merge, IrDominators dom) {
    var exits = region.Where(block => !ReferenceEquals(block, merge) && dom.Dominates(destination, block))
      .Where(block => block.Successors.Any(next => ReferenceEquals(next, merge)
                                                 || !dom.Dominates(destination, next))).ToArray();
    return exits.All(exit => exit.Terminator is IrBr branch && ReferenceEquals(branch.Target, merge))
      ? exits : [];
  }

  // Array releases cannot receive null. The shared suffix is transparent, so release on the
  // boundary of the dominated region instead of carrying a nullable pointer through that suffix.
  private static void MoveArray(IrBasicBlock source, IrCall allocation, IrCall free, IrBasicBlock destination,
      IrBasicBlock merge, List<IrBasicBlock> region, IrDominators dom) {
    var boundary = region.Where(block => !ReferenceEquals(block, merge) && dom.Dominates(destination, block))
      .Select(block => (Block: block, Targets: block.Successors.Distinct()
        .Where(next => ReferenceEquals(next, merge) || !dom.Dominates(destination, next)).ToArray()))
      .Where(edge => edge.Targets.Length != 0).ToArray();
    source.Remove(allocation);
    destination.InsertAt(destination.Phis.Count(), allocation);

    var freeArgs = free.Args.ToArray();
    var callee = free.Callee;
    free.Parent!.Remove(free);
    var firstRelease = true;
    IrCall Release() {
      if (!firstRelease)
        return new IrCall(free.Type, callee, freeArgs, free.Convention);
      firstRelease = false;
      return free;
    }
    var fn = source.Parent!;
    foreach (var (block, targets) in boundary) {
      if (block.Successors.Distinct().Count() == targets.Length) {
        block.InsertBefore(Release(), block.Terminator!);
        continue;
      }

      // Some successors still need the array. Split only the leaving edges, retaining
      // the original incoming values in all existing successor phis.
      var replacements = new Dictionary<IrBasicBlock, IrBasicBlock>();
      foreach (var target in targets) {
        var index = fn.Blocks.Count;
        string label;
        do {
          label = $"allocsink.cleanup.{index++}";
        } while (fn.Blocks.Any(candidate => candidate.Label == label));
        var split = fn.CreateBlock(label);
        split.Append(Release());
        split.Append(new IrBr(target));
        foreach (var phi in target.Phis)
          phi.RenameIncomingBlock(block, split);
        replacements.Add(target, split);
      }

      IrBasicBlock Retarget(IrBasicBlock target) => replacements.GetValueOrDefault(target, target);
      switch (block.Terminator) {
        case IrCondBr branch:
          branch.IfTrue = Retarget(branch.IfTrue);
          branch.IfFalse = Retarget(branch.IfFalse);
          break;
        case IrSwitch sw:
          var replacement = new IrSwitch(sw.Condition, Retarget(sw.DefaultTarget));
          foreach (var (value, target) in sw.Cases)
            replacement.AddCase(value, Retarget(target));
          sw.EraseFromParent();
          block.Append(replacement);
          break;
      }
    }
  }

  private static void Move(IrBasicBlock source, IrCall allocation, IrCall free, IrBasicBlock destination,
      IrBasicBlock merge, IrBasicBlock[] cleanupBlocks, List<IrBasicBlock> region, IrValue? consumedInput) {
    source.Remove(allocation);
    destination.InsertAt(destination.Phis.Count(), allocation);

    if (cleanupBlocks.Length != 0) {
      merge.Remove(free);
      cleanupBlocks[0].InsertBefore(free, cleanupBlocks[0].Terminator!);
      foreach (var block in cleanupBlocks.Skip(1))
        block.InsertBefore(new IrCall(free.Type, free.Callee, free.Args.ToArray(), free.Convention), block.Terminator!);
      return;
    }

    // Propagate the owned handle only along paths that executed the allocation. An intermediate
    // join can have both kinds of incoming edge, so repair SSA there rather than using a block
    // dominance test as a substitute for edge-specific liveness.
    var empty = new IrNullPtr();
    free.SetOperand(1, MergeLifetimeValue(region, source, destination, merge, empty, allocation));
    if (consumedInput is null)
      return;

    // Substring producers consume their input. The original owner must also die on a path
    // that skips the producer. No heap operation can intervene on such a path.
    var bypassInput = MergeLifetimeValue(region, source, destination, merge, consumedInput, empty);
    merge.InsertBefore(new IrCall(IrType.Void, free.Callee, [bypassInput], free.Convention), free);
  }

  private static IrValue MergeLifetimeValue(List<IrBasicBlock> region, IrBasicBlock source,
      IrBasicBlock destination, IrBasicBlock merge, IrValue skipped, IrValue taken) {
    var values = new Dictionary<IrBasicBlock, IrValue> { [source] = skipped };
    foreach (var block in region.Skip(1)) {
      if (ReferenceEquals(block, destination)) {
        values[block] = taken;
        continue;
      }
      var predecessors = block.Predecessors.ToArray();
      var first = values[predecessors[0]];
      if (predecessors.All(pred => ReferenceEquals(values[pred], first))) {
        values[block] = first;
        continue;
      }
      var phi = block.AppendPhi(new IrPhi(taken.Type));
      foreach (var pred in predecessors)
        phi.AddIncoming(values[pred], pred);
      values[block] = phi;
    }
    return values[merge];
  }

  private static string? ReleaseName(IrCall call) {
    if (call.Callee is not IrFunction { IsDeclaration: true } callee)
      return null;
    return (callee.Name, call.ArgCount) switch {
      ("rt_str_const", 2) or ("rt_str_dup", 1) or ("rt_str_chr", 1)
        or ("rt_str_space", 1) or ("rt_str_string", 2)
        or ("rt_str_left" or "rt_str_right" or "rt_str_mid2" or "rt_str_repeat", 2)
        or ("rt_str_mid", 3) => _FREE,
      ("rt_arr_alloc" or "rt_arr_alloc_nz", 1) => "rt_arr_free",
      ("rt_arr_alloc_ptr", 1) => "rt_arr_free_ptr",
      _ => null,
    };
  }

  private static int ConsumedOperand(IrCall call) => call.Callee is IrFunction callee ? callee.Name switch {
    "rt_str_left" or "rt_str_right" or "rt_str_mid" or "rt_str_mid2" => 1,
    "rt_str_repeat" => 2, // count-first ABI
    _ => 0,
  } : 0;

  private static bool IsUniqueOwnedInput(IrValue value)
    => value.Type == IrType.Ptr && value.Users.Count == 1
      && value is IrCall { Callee: IrFunction { IsDeclaration: true, Name:
        "rt_str_const" or "rt_str_dup" or "rt_str_chr" or "rt_str_space" or "rt_str_string" } };

  private static bool IsRelease(IrCall call, IrCall allocation, string name) {
    if (call.Callee is not IrFunction { IsDeclaration: true } callee || callee.Name != name
        || call.ArgCount != (name == _FREE ? 1 : 2) || !ReferenceEquals(call.GetOperand(1), allocation))
      return false;
    if (name == _FREE)
      return true;
    var allocatedCount = allocation.GetOperand(1);
    var releasedCount = call.GetOperand(2);
    return ReferenceEquals(allocatedCount, releasedCount)
      || allocatedCount is IrConstantInt a && releasedCount is IrConstantInt b
        && a.Type == b.Type && a.Value == b.Value;
  }

  private static bool CollectReaders(IrValue value, IrCall free, bool isArray, HashSet<IrInstruction> readers,
      bool borrowedOnly = false) {
    foreach (var user in value.Users.Distinct()) {
      if (ReferenceEquals(user, free))
        continue;
      if (isArray) {
        switch (user) {
          case IrLoad { IsDeviceRead: false } load when ReferenceEquals(load.Pointer, value):
          case IrStore { IsPackedMode13Write: false } store when ReferenceEquals(store.Pointer, value)
                                                               && !ReferenceEquals(store.Value, value):
            readers.Add(user);
            break;
          case IrGep gep when ReferenceEquals(gep.BasePtr, value) && !ReferenceEquals(gep.ByteOffset, value):
          case IrCast { Op: IrCastOp.BitCast } cast when ReferenceEquals(cast.Value, value)
                                                       && cast.Type.IsPointer:
            if (readers.Add(user) && !CollectReaders(user, free, true, readers))
              return false;
            break;
          default:
            return false; // address identity, capture or an unmodelled use
        }
      } else if (user is IrPhi phi && phi.Type == IrType.Ptr) {
        if (readers.Add(phi) && !CollectReaders(phi, free, false, readers, borrowedOnly: true))
          return false;
      } else if (IsStringReader(user, value)
                 && (!borrowedOnly || IsBorrowedPhiRead(user))) {
        readers.Add(user);
      } else
        return false;
    }
    return true;
  }

  private static bool IsStringReader(IrInstruction user, IrValue value)
    => user is IrCall { Callee: IrFunction { IsDeclaration: true } callee } call
      && call.ArgCount > 0 && ReferenceEquals(call.GetOperand(1), value)
      && callee.Name is "rt_str_dup" or "rt_str_len_borrow" or "rt_str_char_at_borrow";

  private static bool IsBorrowedPhiRead(IrInstruction instruction)
    => instruction is IrCall { Callee: IrFunction { IsDeclaration: true, Name:
        "rt_str_len_borrow" or "rt_str_char_at_borrow" }, ArgCount: > 0 } call
      && call.GetOperand(1) is IrPhi;

  private static bool IsTransparent(IrInstruction instruction) {
    if (instruction is IrCall { Callee: IrFunction { Name: _FREE, IsDeclaration: true }, ArgCount: 1 } call
        && call.GetOperand(1) is IrNullPtr)
      return true;
    return instruction is IrBinary or IrCmp or IrCast or IrGep or IrSelect or IrPhi or IrBr or IrCondBr or IrSwitch
      && IrEffects.ForInstruction(instruction).IsEffectFree;
  }

  /// <summary>
  /// The available module is the observation boundary. Explicit free-space queries, current
  /// and potential in-place growth, opaque calls and bodies with hidden control/memory effects
  /// conservatively prevent sinking even when they are outside the immediate lifetime.
  /// </summary>
  private static bool HasHeapObserver(IrFunction fn) {
    if (fn.Module is { AllocationSinkingDenied: true } or { ProcedureLoweringDeclines.Count: > 0 })
      return true;
    var functions = fn.Module?.Functions ?? [fn];
    foreach (var function in functions) {
      if (function.HasInlineAsm || function.HasErrorHandler || function.MayGainCallers)
        return true;
      foreach (var call in function.AllInstructions.OfType<IrCall>()) {
        if (call.Callee is not IrFunction callee)
          return true;
        if (!callee.IsDeclaration) {
          if (!functions.Contains(callee))
            return true;
          continue;
        }
        if (callee.Name is "rt_ems_fre" or "rt_fre" or "rt_str_append_lit" or "rt_str_append_var"
            or "rt_str_concat" or "rt_str_concat_n" or "rt_str_coalesce_begin"
            or "rt_str_coalesce_end")
          return true;
        if (IrEffects.ForCall(call) == IrEffectSummary.UnknownExternal && !IsKnownOutput(callee.Name))
          return true;
      }
    }
    return false;
  }

  // DOS runtime contracts: each heap starts empty and has 0xfff0 usable bytes.
  // Nonempty strings have a four-byte header and one of 511 usable descriptors.
  // Bound cumulative demand (not just live demand), even across mutually exclusive
  // branches, so neither compaction nor a topmost-block free is needed to fit.
  private const int _HEAP_LIMIT = 0xfff0;
  private const int _STRING_LIMIT = 32750;
  private const int _HANDLE_LIMIT = 511;

  private readonly record struct HeapDemand(long StringBytes, long Handles, long ArrayBytes) {
    public static HeapDemand operator +(HeapDemand a, HeapDemand b)
      => new(a.StringBytes + b.StringBytes, a.Handles + b.Handles, a.ArrayBytes + b.ArrayBytes);
    public bool Fits => this.StringBytes <= _HEAP_LIMIT && this.Handles <= _HANDLE_LIMIT
      && this.ArrayBytes <= _HEAP_LIMIT;
  }

  private static bool HasBoundedHeapDemand(IrFunction fn) {
    var functions = (fn.Module?.Functions ?? [fn]).Where(function => !function.IsDeclaration).ToArray();
    var memo = new Dictionary<IrFunction, HeapDemand>();
    var active = new HashSet<IrFunction>();

    bool Measure(IrFunction function, out HeapDemand demand) {
      if (memo.TryGetValue(function, out demand))
        return true;
      // Refuse recursion and very deep call graphs rather than relying on the
      // analyzer's own call stack for an unbounded computation.
      if (active.Count >= 128 || !active.Add(function))
        return false;
      foreach (var call in function.AllInstructions.OfType<IrCall>()) {
        if (call.Callee is not IrFunction callee)
          return false;
        HeapDemand amount;
        if (callee.IsDeclaration) {
          if (!MeasureAllocation(call, callee.Name, out amount))
            return false;
        } else if (!Measure(callee, out amount))
          return false;
        demand += amount;
        if (!demand.Fits)
          return false;
      }
      if (demand != default && !IsAcyclic(function))
        return false;
      active.Remove(function);
      memo.Add(function, demand);
      return true;
    }

    // Counting every definition as an additional entry deliberately overestimates
    // real closed-program demand; it also covers isolated IR test functions.
    var total = new HeapDemand();
    foreach (var function in functions) {
      if (!Measure(function, out var demand))
        return false;
      total += demand;
      if (!total.Fits)
        return false;
    }
    return true;
  }

  private static bool IsAcyclic(IrFunction function) {
    if (function.AddressTakenBlocks().Count != 0)
      return false;
    var indegree = function.Blocks.ToDictionary(block => block, block => block.Predecessors.Count());
    var ready = new Queue<IrBasicBlock>(function.Blocks.Where(block => indegree[block] == 0));
    var visited = 0;
    while (ready.TryDequeue(out var block)) {
      ++visited;
      foreach (var next in block.Successors.Distinct())
        if (!indegree.TryGetValue(next, out var count))
          return false;
        else if ((indegree[next] = count - 1) == 0)
          ready.Enqueue(next);
    }
    return visited == indegree.Count;
  }

  private static bool MeasureAllocation(IrCall call, string name, out HeapDemand demand) {
    demand = default;
    if (IsKnownOutput(name) || (IrEffects.ForCall(call).Effects & IrEffectKind.MayAllocate) == 0)
      return true;
    if (name is "rt_arr_alloc" or "rt_arr_alloc_nz" or "rt_arr_alloc_ptr") {
      var scale = name == "rt_arr_alloc_ptr" ? 2 : 1;
      if (call.ArgCount != 1 || !TryCount(call.GetOperand(1), _HEAP_LIMIT / scale, out var count))
        return false;
      demand = new(0, 0, count * scale);
      return true;
    }
    if (!TryStringLength(call, 0, out var length))
      return false;
    if (length != 0)
      demand = new(length + 4, 1, 0);
    return true;
  }

  private static bool TryCount(IrValue value, int limit, out long count) {
    count = 0;
    if (value is not IrConstantInt constant || constant.Value < 0 || constant.Value > limit)
      return false;
    count = constant.Value;
    return true;
  }

  private static bool TryStringLength(IrValue value, int depth, out long length) {
    length = 0;
    if (depth >= 64)
      return false;
    if (value is IrNullPtr)
      return true;
    if (value is IrPhi phi) {
      foreach (var operand in phi.Operands) {
        if (!TryStringLength(operand, depth + 1, out var incoming))
          return false;
        length = Math.Max(length, incoming);
      }
      return phi.Operands.Count != 0;
    }
    if (value is not IrCall { Callee: IrFunction { IsDeclaration: true } callee } call)
      return false;
    switch (callee.Name, call.ArgCount) {
      case ("rt_str_const", 2):
        return TryCount(call.GetOperand(2), _STRING_LIMIT, out length);
      case ("rt_str_space", 1):
      case ("rt_str_string", 2):
        return TryCount(call.GetOperand(1), _STRING_LIMIT, out length);
      case ("rt_str_chr", 1):
        length = 1;
        return true;
      case ("rt_str_dup", 1):
      case ("rt_str_left" or "rt_str_right" or "rt_str_mid2", 2):
      case ("rt_str_mid", 3):
        return TryStringLength(call.GetOperand(1), depth + 1, out length);
      case ("rt_str_repeat", 2):
        if (!TryCount(call.GetOperand(1), _STRING_LIMIT, out var count)
            || !TryStringLength(call.GetOperand(2), depth + 1, out var inputLength))
          return false;
        length = count * inputLength;
        return length <= _STRING_LIMIT;
      default:
        return false;
    }
  }

  private static bool IsKnownOutput(string name) => name is
    "rt_print_str" or "rt_print_strvar" or "rt_print_strview" or "rt_print_nl" or "rt_print_comma"
    or "rt_print_i8" or "rt_print_i16" or "rt_print_i32" or "rt_print_i64" or "rt_print_i64x"
    or "rt_print_u8" or "rt_print_u16" or "rt_print_u32" or "rt_print_u64"
    or "rt_print_single" or "rt_print_double" or "rt_print_ext" or "rt_print_tab" or "rt_print_spc";
}
