namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0290 — reuses non-escaping array-heap and invariant string temporaries across counted-loop iterations.
///
/// <para>
/// The runtime array allocator returns zero-filled storage. Keeping one block live across iterations is
/// therefore legal only when every read in an iteration is preceded by writes covering the bytes it
/// reads; otherwise the second iteration could observe bytes left by the first instead of the fresh
/// zeroes a new allocation supplied. This pass proves that property directly over the buffer's typed
/// load/store uses.
/// </para>
///
/// <para>
/// The array proof is deliberately strict: one straight-line counted work path, one
/// <c>rt_arr_alloc</c>/<c>rt_arr_free</c> pair, a constant byte size, no other calls, and no pointer escape. Those restrictions do two jobs. They make the
/// allocation execute on every iteration, and they keep the array block topmost in PB's bump allocator,
/// so hoisting the allocation and sinking the free changes neither the address-space lifetime nor the
/// allocator's rollback behaviour.
/// </para>
/// </summary>
public static class LoopTemporaryReuse {

  private const string _ALLOC = "rt_arr_alloc";
  private const string _FREE = "rt_arr_free";
  private const string _ALLOC_PTR = "rt_arr_alloc_ptr";
  private const string _FREE_PTR = "rt_arr_free_ptr";

  /// <summary>Reuses qualifying loop temporaries; returns the number of allocation/free pairs moved.</summary>
  public static int Run(IrFunction function) => Run(function, stringsOnly: false);

  /// <summary>Expose private string lifetimes before portable runtime declarations gain bodies.</summary>
  internal static void RunBeforePortableRuntime(IrModule module) {
    foreach (var function in module.Functions.ToList()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm
          || !function.AllInstructions.OfType<IrCall>().Any(call =>
            IsCall(call, "rt_str_string", 2) || IsCall(call, "rt_str_space", 1) || IsIntegerFormatter(call, out _)))
        continue;
      Mem2Reg.Run(function);
      Run(function, stringsOnly: true);
    }
  }

  private static int Run(IrFunction function, bool stringsOnly) {
    ArgumentNullException.ThrowIfNull(function);
    if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm || function.Entry is null)
      return 0;

    if (!stringsOnly)
      RemoveEmptyReleases(function);

    var changed = 0;
    foreach (var header in function.Blocks.ToList()) {
      if (header.Parent is null || CountedLoop.Match(function, header) is not { Trips: > 1 } loop)
        continue;
      if (TryReuse(loop, stringsOnly))
        ++changed;
    }
    return changed;
  }

  /// <summary>
  /// REDIM releases what the array held before, which in a loop that ends in ERASE is never anything:
  /// the release of a null block does nothing and would only stand between the loop and the proof.
  /// </summary>
  private static void RemoveEmptyReleases(IrFunction function) {
    foreach (var call in function.AllInstructions.OfType<IrCall>().ToList())
      if ((IsCall(call, _FREE, 2) || IsCall(call, _FREE_PTR, 2)) && IsNull(call.GetOperand(1))) {
        var bytes = call.GetOperand(2);
        call.DropOperandUses();
        call.Parent!.Remove(call);
        while (bytes is IrBinary { HasNoUsers: true, Op: IrBinaryOp.Mul } product) {     // the byte count was only for the call
          bytes = product.Lhs;
          product.DropOperandUses();
          product.Parent!.Remove(product);
        }
      }

    static bool IsNull(IrValue pointer) => pointer is IrNullPtr
      || pointer is IrPhi { Operands.Count: > 0 } phi
        && phi.Operands.All(incoming => incoming is IrNullPtr || ReferenceEquals(incoming, phi));
  }

  private static bool TryReuse(CountedLoop loop, bool stringsOnly) {
    if (loop.Preheader.Terminator is not IrBr preBranch || !ReferenceEquals(preBranch.Target, loop.Header)
        || loop.Header.Terminator is not IrCondBr branch || !ReferenceEquals(branch.IfFalse, loop.Exit))
      return false;

    var exitPredecessors = loop.Exit.Predecessors.ToList();
    if (exitPredecessors.Count != 1 || !ReferenceEquals(exitPredecessors[0], loop.Header))
      return false;

    // Hoisting changes the relative order only against the header. Keep that header to phi selection,
    // the CountedLoop matcher’s own comparison and its branch; admitting arbitrary "pure-looking"
    // arithmetic here would also admit operations whose exceptional behaviour can precede OOM.
    if (loop.Header.Instructions.Any(instruction => instruction is not IrPhi
          && !ReferenceEquals(instruction, loop.Test) && instruction is not IrCondBr))
      return false;

    if (TryWorkPath(loop, branch, out var body)) {
      var calls = body.OfType<IrCall>().ToList();
      if (TryReuseLiteralPrefix(loop, body, calls) || TryReuseFilledString(loop, body, calls, preBranch)
          || TryReuseString(loop, body, calls, preBranch))
        return true;
      return !stringsOnly && TryReuseArray(loop, body, calls, preBranch, branching: null);
    }

    if (!TryBranchRegion(loop, branch, out var branching))
      return false;
    body = branching.SelectMany(block => block.Instructions).ToList();
    var branchCalls = body.OfType<IrCall>().ToList();
    return TryReuseFilledString(loop, body, branchCalls, preBranch, branching)
      || !stringsOnly && TryReuseArray(loop, body, branchCalls, preBranch, branching);
  }

  private static bool TryReuseArray(CountedLoop loop, List<IrInstruction> body, List<IrCall> calls,
      IrBr preBranch, List<IrBasicBlock>? branching) {
    var allocations = calls.Where(call => IsCall(call, _ALLOC, 1) || IsCall(call, _ALLOC_PTR, 1)).ToList();
    var frees = calls.Where(call => IsCall(call, _FREE, 2) || IsCall(call, _FREE_PTR, 2)).ToList();
    if (calls.Count != 2 || allocations.Count != 1 || frees.Count != 1)
      return false;                         // another call could allocate, escape, or observe heap state

    var allocation = allocations[0];
    var free = frees[0];
    var pointerElements = IsCall(allocation, _ALLOC_PTR, 1);
    if (!allocation.Type.IsFarPointer || !IsCall(free, pointerElements ? _FREE_PTR : _FREE, 2)
        || !TryConstantInteger(allocation.GetOperand(1), out var size) || size <= 0
        || !ReferenceEquals(free.GetOperand(1), allocation)
        || !TryConstantInteger(free.GetOperand(2), out var freedSize) || freedSize != size)
      return false;

    // Keyed by identity: two structurally equal instructions are still two different positions on
    // the path, which is the whole point of an ordering index.
    var positions = new Dictionary<IrInstruction, int>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < body.Count; ++i)
      positions[body[i]] = i;
    var allocationIndex = positions[allocation];
    var freeIndex = positions[free];
    if (allocationIndex >= freeIndex
        || !PrivateWithinLifetime(allocation, free, positions, allocationIndex, freeIndex))
      return false;
    var beforeAllocation = body.Take(allocationIndex);
    var safeToHoist = beforeAllocation.All(instruction =>
      IsSafeBeforeFill(instruction) || TryConstantInteger(instruction, out _));
    var conditional = branching is not null &&
      (!ReferenceEquals(allocation.Parent, branching[0]) || !ReferenceEquals(free.Parent, branching[^1]) || !safeToHoist);
    if (branching is null) {
      if (!safeToHoist || !ReadsSeeCurrentIterationWrites(allocation, body, allocationIndex, freeIndex, size, pointerElements))
        return false;
    } else if (!BranchReadsSeeCurrentWrites(allocation, free, branching, size, pointerElements))
      return false;

    // Resolve every insertion point before mutating either block. Apart from being tidier, this means
    // malformed hand-built IR is declined atomically rather than being left half-hoisted.
    var exitAnchor = loop.Exit.Instructions.FirstOrDefault(instruction => instruction is not IrPhi);
    if (exitAnchor is null)
      return false;

    // Lowering intentionally leaves REDIM's constant extent/address arithmetic in explicit IR until
    // the ordinary constant folder runs. O0290 runs before unrolling and therefore before that fold;
    // make the lifetime-moved calls independent of their old body-local arithmetic before moving them.
    allocation.SetOperand(1, new IrConstantInt(allocation.GetOperand(1).Type, size));
    free.SetOperand(2, new IrConstantInt(free.GetOperand(2).Type, size));

    if (conditional) {
      ReuseConditionalArray(loop, allocation, free, preBranch, exitAnchor);
      return true;
    }
    allocation.Parent!.Remove(allocation);
    loop.Preheader.InsertBefore(allocation, preBranch);
    free.Parent!.Remove(free);
    loop.Exit.InsertBefore(free, exitAnchor);
    return true;
  }

  /// <summary>Allocate lazily: DOS offset zero can be a live array, so track initialization separately.</summary>
  private static void ReuseConditionalArray(CountedLoop loop, IrCall allocation, IrCall free,
      IrBr preBranch, IrInstruction exitAnchor) {
    var function = loop.Header.Parent!;
    var entry = function.Entry!;
    var address = entry.InsertAt(0, new IrAlloca(allocation.Type));
    var initialized = entry.InsertAt(0, new IrAlloca(IrType.I1));
    loop.Preheader.InsertBefore(new IrStore(new IrNullPtr(allocation.Type), address), preBranch);
    loop.Preheader.InsertBefore(new IrStore(IrBuilder.ConstBool(false), initialized), preBranch);

    var work = allocation.Parent!;
    var allocate = function.CreateBlock(work.Label + ".reuse.allocate");
    var continuation = function.CreateBlock(work.Label + ".reuse.continue");
    MoveTail(work, allocation, continuation);
    continuation.Remove(allocation);
    free.Parent!.Remove(free);
    var current = continuation.InsertAt(0, new IrLoad(allocation.Type, address));
    allocation.ReplaceAllUsesWith(current);

    var ready = work.Append(new IrLoad(IrType.I1, initialized));
    work.Append(new IrCondBr(ready, continuation, allocate));
    allocate.Append(allocation);
    allocate.Append(new IrStore(allocation, address));
    allocate.Append(new IrStore(IrBuilder.ConstBool(true), initialized));
    allocate.Append(new IrBr(continuation));

    var cleanup = function.CreateBlock(loop.Exit.Label + ".reuse.free");
    var after = function.CreateBlock(loop.Exit.Label + ".reuse.continue");
    MoveTail(loop.Exit, exitAnchor, after);
    var allocated = loop.Exit.Append(new IrLoad(IrType.I1, initialized));
    var retained = loop.Exit.Append(new IrLoad(allocation.Type, address));
    loop.Exit.Append(new IrCondBr(allocated, cleanup, after));
    free.SetOperand(1, retained);
    cleanup.Append(free);
    cleanup.Append(new IrBr(after));

    // The two private cells are construction scaffolding only; promote into loop and join phis.
    Mem2Reg.RunForFaithfulSelection(function);
  }

  private static void MoveTail(IrBasicBlock from, IrInstruction first, IrBasicBlock to) {
    foreach (var successor in from.Successors.ToList())
      foreach (var phi in successor.Phis)
        phi.RenameIncomingBlock(from, to);
    foreach (var instruction in from.Instructions.SkipWhile(i => !ReferenceEquals(i, first)).ToList()) {
      from.Remove(instruction);
      to.Append(instruction);
    }
  }

  /// <summary>
  /// Flattens a single-entry straight-line iteration. Every block must be reached exactly once
  /// per trip; external entries, early exits and internal cycles are not lifetime proofs.
  /// </summary>
  private static bool TryWorkPath(CountedLoop loop, IrCondBr branch, out List<IrInstruction> body) {
    body = [];
    var visited = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) { loop.Header };
    var previous = loop.Header;
    var current = branch.IfTrue;
    while (!ReferenceEquals(current, loop.Header)) {
      if (!loop.Region.Contains(current) || !visited.Add(current)
          || current.Terminator is not IrBr next
          || current.Predecessors.ToList() is not [var predecessor]
          || !ReferenceEquals(predecessor, previous))
        return false;
      body.AddRange(current.Instructions);
      previous = current;
      current = next.Target;
    }
    return ReferenceEquals(previous, loop.Latch) && visited.SetEquals(loop.Region);
  }

  /// <summary>Accepts an acyclic single-entry iteration whose only exit is its back edge.</summary>
  private static bool TryBranchRegion(CountedLoop loop, IrCondBr branch, out List<IrBasicBlock> ordered) {
    ordered = [];
    var entry = branch.IfTrue;
    if (ReferenceEquals(entry, loop.Header) || !loop.Region.Contains(entry))
      return false;
    var remaining = new HashSet<IrBasicBlock>(loop.Region, ReferenceEqualityComparer.Instance);
    remaining.Remove(loop.Header);
    foreach (var block in remaining) {
      if (ReferenceEquals(block, entry)) {
        if (block.Predecessors.ToList() is not [var predecessor] || !ReferenceEquals(predecessor, loop.Header))
          return false;
      } else if (block.Predecessors.Any(predecessor => !remaining.Contains(predecessor)))
        return false;
      if (ReferenceEquals(block, loop.Latch)) {
        if (block.Terminator is not IrBr back || !ReferenceEquals(back.Target, loop.Header))
          return false;
      } else if (block.Terminator is not (IrBr or IrCondBr)
          || block.Successors.Any(successor => !remaining.Contains(successor)))
        return false;
    }

    // Topological order establishes that every path visits the entry and eventually the latch.
    // No internal cycle, early exit, unreachable predecessor or second back edge is accepted.
    ordered.Add(entry);
    remaining.Remove(entry);
    while (remaining.Count > 0) {
      var ready = remaining.FirstOrDefault(block => block.Predecessors.All(p => !remaining.Contains(p)));
      if (ready is null)
        return false;
      ordered.Add(ready);
      remaining.Remove(ready);
    }
    return ReferenceEquals(ordered[^1], loop.Latch);
  }

  private sealed record LifetimeState(bool Live, List<(long Start, long End)> Written);

  /// <summary>Proves balanced lifetimes and definite writes on the acyclic iteration graph.</summary>
  private static bool BranchReadsSeeCurrentWrites(IrCall allocation, IrCall free,
      List<IrBasicBlock> blocks, long size, bool pointerElements) {
    var outgoing = new Dictionary<IrBasicBlock, LifetimeState>(ReferenceEqualityComparer.Instance);
    foreach (var block in blocks) {
      var live = false;
      List<(long Start, long End)> written = [];
      if (!ReferenceEquals(block, blocks[0])) {
        var incoming = block.Predecessors.Select(predecessor => outgoing[predecessor]).ToList();
        live = incoming[0].Live;
        // A live/dead join means a path bypasses either allocation or release.
        if (incoming.Any(state => state.Live != live))
          return false;
        if (live) {
          written = [.. incoming[0].Written];
          foreach (var predecessor in incoming.Skip(1))
            written = IntersectCoverage(written, predecessor.Written);
        }
      }
      foreach (var instruction in block.Instructions) {
        if (ReferenceEquals(instruction, allocation)) {
          if (live)
            return false;
          live = true;
          written.Clear();
        } else if (ReferenceEquals(instruction, free)) {
          if (!live)
            return false;
          live = false;
          written.Clear();
        } else if (live) {
          if (!TrackCoverage(allocation, instruction, size, written, pointerElements))
            return false;
        } else if (instruction is IrLoad load && DerivedFrom(load.Pointer, allocation)
            || instruction is IrStore store && DerivedFrom(store.Pointer, allocation))
          return false;
      }
      outgoing[block] = new(live, written);
    }
    return !outgoing[blocks[^1]].Live;
  }

  private static List<(long Start, long End)> IntersectCoverage(
      List<(long Start, long End)> left, List<(long Start, long End)> right) {
    var result = new List<(long Start, long End)>();
    foreach (var a in left)
      foreach (var b in right) {
        var start = Math.Max(a.Start, b.Start);
        var end = Math.Min(a.End, b.End);
        if (start < end)
          AddCoverage(result, (start, end));
      }
    return result;
  }

  /// <summary>Refills a private, exact-length string at the original allocation point.</summary>
  private static bool TryReuseFilledString(CountedLoop loop, List<IrInstruction> body,
      List<IrCall> calls, IrBr preBranch, List<IrBasicBlock>? branching = null) {
    if (loop.Header.Parent?.Module is not { } module
        || calls.FirstOrDefault() is not { } allocation
        || !Equals(allocation.Type, IrType.Ptr)
        || (branching is null && body.TakeWhile(instruction => !ReferenceEquals(instruction, allocation))
          .Any(instruction => !IsSafeBeforeFill(instruction))))
      return false;
    if (!TryPrintConsumer(allocation, calls, branching is not null, out var print, out var file))
      return false;
    var exitAnchor = loop.Exit.Instructions.FirstOrDefault(instruction => instruction is not IrPhi);
    if (exitAnchor is null)
      return false;

    if (IsIntegerFormatter(allocation, out var signed))
      return ReuseFormattedNumber(module, loop, allocation, print, exitAnchor, file, branching, signed);

    // O0287 already eliminates the allocation for direct PRINT CHR$; do not preempt it.
    var isSpace = IsCall(allocation, "rt_str_space", 1);
    if (!isSpace && !IsCall(allocation, "rt_str_string", 2))
      return false;
    var request = allocation.GetOperand(1);
    var characterIndex = allocation.ArgCount;
    var character = isSpace ? IrBuilder.ConstI32(' ') : allocation.GetOperand(characterIndex);
    if (!Equals(character.Type, IrType.I32) || !Equals(request.Type, IrType.I32))
      return false;
    var fixedLength = TryConstantInteger(request, out var length);
    if (fixedLength ? length is <= 0 or > 32750 : !IsWordCount(request, loop))
      return false;

    if (!fixedLength || branching is not null)
      return ReuseCapacity(module, loop, allocation, print, request, character, exitAnchor, file, branching);
    var refill = Declare(module, "rt_str_refill", IrType.Void, IrType.Ptr, IrType.I32);
    var free = Declare(module, "rt_str_free", IrType.Void, IrType.Ptr);
    if (!isSpace) {
      allocation.Parent!.InsertBefore(new IrCall(IrType.Void, refill, [allocation, character]), allocation);
      allocation.SetOperand(characterIndex, IrBuilder.ConstI32(0));
    }
    allocation.SetOperand(1, IrBuilder.ConstI32((int)length));
    allocation.Parent!.Remove(allocation);
    loop.Preheader.InsertBefore(allocation, preBranch);
    ReplacePrintWithView(module, print, allocation, IrBuilder.ConstI32((int)length), file);
    loop.Exit.InsertBefore(new IrCall(IrType.Void, free, [allocation]), exitAnchor);
    return true;
  }

  private static bool TryPrintConsumer(IrCall allocation, List<IrCall> calls, bool branching,
      out IrCall print, out bool file) {
    // The usual source-level PRINT consumes the result. Its full-range view is equivalent
    // because this producer's exact length is known and every byte is freshly overwritten.
    print = null!;
    file = false;
    if (allocation.Users.ToList() is not [IrCall consumer] || !calls.Any(call => ReferenceEquals(call, consumer)))
      return false;
    print = consumer;
    file = IsCall(print, "rt_fprint_strvar", 2);
    if ((!file && !IsCall(print, "rt_print_strvar", 1))
        || !ReferenceEquals(print.GetOperand(file ? 2 : 1), allocation)
        || (file && (!Equals(print.GetOperand(1).Type, IrType.I32)
          || ReferenceEquals(print.GetOperand(1), allocation))))
      return false;
    if (branching && calls.Any(call => !ReferenceEquals(call.Parent, allocation.Parent)))
      return false;
    var printed = false;
    foreach (var call in calls) {
      if (ReferenceEquals(call, allocation))
        continue;
      if (ReferenceEquals(call, consumer)) {
        printed = true;
        continue;
      }
      if (!printed || (file
          ? !IsCall(call, "rt_fprint_nl", 1) || !SameFile(call.GetOperand(1), print.GetOperand(1))
          : !IsCall(call, "rt_print_nl", 0)))
        return false;
    }
    return true;
  }

  /// <summary>Fuse a literal prefix and STR$ without materializing either operand or an assignment copy.</summary>
  private static bool TryReuseLiteralPrefix(CountedLoop loop, List<IrInstruction> body, List<IrCall> calls) {
    if (loop.Header.Parent?.Module is not { } module || calls.Count < 4)
      return false;
    var (prefix, number, concat) = (calls[0], calls[1], calls[2]);
    if (!IsCall(prefix, "rt_str_const", 2) || !IsIntegerFormatter(number, out var signed)
        || !IsCall(concat, "rt_str_concat", 2)
        || prefix.GetOperand(1) is not IrGlobalVariable { Bytes: { } bytes }
        || prefix.GetOperand(2) is not IrConstantInt { Value: > 0 and <= 48 } count
        || count.Value > bytes.Length
        || !ReferenceEquals(concat.GetOperand(1), prefix) || !ReferenceEquals(concat.GetOperand(2), number)
        || prefix.Users.Count != 1 || number.Users.Count != 1
        || body.TakeWhile(i => !ReferenceEquals(i, concat))
          .Any(i => !ReferenceEquals(i, prefix) && !ReferenceEquals(i, number) && !IsSafeBeforeFill(i)))
      return false;

    IrPhi? previous = null;
    IrCall? oldFree = null, finalFree = null, duplicate = null;
    var consumer = concat;
    var tail = calls.Skip(2).ToList();
    if (calls.Count >= 6 && IsCall(calls[3], "rt_str_free", 1)
        && IsCall(calls[4], "rt_str_dup", 1) && ReferenceEquals(calls[4].GetOperand(1), concat)
        && calls[3].GetOperand(1) is IrPhi phi && ReferenceEquals(phi.Parent, loop.Header)) {
      previous = phi;
      oldFree = calls[3];
      duplicate = calls[4];
      if (!PrivateAssignment(loop, concat, previous, oldFree, duplicate, out finalFree))
        return false;
      consumer = duplicate;
      tail = calls.Skip(4).ToList();
    }
    if (!TryPrintConsumer(consumer, tail, false, out var print, out var file)
        || loop.Exit.Instructions.FirstOrDefault(i => i is not IrPhi) is not { } exitAnchor)
      return false;

    var reuse = Declare(module, "rt_str_reuse_prefix_i32", IrType.Ptr,
      IrType.Ptr, IrType.I32, IrType.Ptr, IrType.I32);
    var len = Declare(module, "rt_str_len_borrow", IrType.I32, IrType.Ptr);
    var free = Declare(module, "rt_str_free", IrType.Void, IrType.Ptr);
    var value = number.GetOperand(1);
    if (value.Type.Bits < 32)
      value = concat.Parent!.InsertBefore(new IrCast(signed ? IrCastOp.SExt : IrCastOp.ZExt, value, IrType.I32), concat);
    var capacity = loop.Header.AppendPhi(new IrPhi(IrType.Ptr));
    capacity.AddIncoming(new IrNullPtr(), loop.Preheader);
    var result = CarryCapacity(loop, null, capacity, concat, reuse, [value, prefix.GetOperand(1), count]);
    var length = print.Parent!.InsertBefore(new IrCall(IrType.I32, len, [result]), print);
    ReplacePrintWithView(module, print, result, length, file);
    loop.Exit.InsertBefore(new IrCall(IrType.Void, free, [capacity]), exitAnchor);

    duplicate?.EraseFromParent();
    oldFree?.EraseFromParent();
    finalFree?.EraseFromParent();
    previous?.EraseFromParent();
    concat.EraseFromParent();
    number.EraseFromParent();
    prefix.EraseFromParent();
    return true;
  }

  private static bool PrivateAssignment(CountedLoop loop, IrCall concat, IrPhi previous,
      IrCall oldFree, IrCall duplicate, out IrCall? finalFree) {
    finalFree = null;
    if (previous.IncomingFrom(loop.Preheader) is not IrNullPtr
        || !ReferenceEquals(previous.IncomingFrom(loop.Latch), concat)
        || concat.Users.Count != 2 || !concat.Users.Contains(previous) || !concat.Users.Contains(duplicate))
      return false;
    foreach (var user in previous.Users) {
      if (ReferenceEquals(user, oldFree))
        continue;
      if (finalFree is not null || user is not IrCall release || !IsCall(release, "rt_str_free", 1)
          || !ReferenceEquals(release.Parent, loop.Exit) || !ReferenceEquals(release.GetOperand(1), previous))
        return false;
      finalFree = release;
    }
    return true;
  }

  private static bool IsIntegerFormatter(IrCall allocation, out bool signed) {
    signed = true;
    if (allocation.ArgCount != 1 || allocation.Callee is not IrFunction { IsDeclaration: true } callee)
      return false;
    var type = allocation.GetOperand(1).Type;
    signed = callee.Name is "rt_str_from_i8" or "rt_str_from_i16" or "rt_str_from_i32";
    return callee.Name switch {
      "rt_str_from_i8" or "rt_str_from_u8" => type.IsInteger && type.Bits == 8,
      "rt_str_from_i16" or "rt_str_from_u16" => type.IsInteger && type.Bits == 16,
      "rt_str_from_i32" => type.IsInteger && type.Bits == 32,
      _ => false,
    };
  }

  private static bool ReuseFormattedNumber(IrModule module, CountedLoop loop, IrCall allocation,
      IrCall print, IrInstruction exitAnchor, bool file, List<IrBasicBlock>? branching, bool signed) {
    var reuse = Declare(module, "rt_str_reuse_i32", IrType.Ptr, IrType.Ptr, IrType.I32);
    var len = Declare(module, "rt_str_len_borrow", IrType.I32, IrType.Ptr);
    var free = Declare(module, "rt_str_free", IrType.Void, IrType.Ptr);
    var value = allocation.GetOperand(1);
    if (value.Type.Bits < 32)
      value = allocation.Parent!.InsertBefore(new IrCast(signed ? IrCastOp.SExt : IrCastOp.ZExt,
        value, IrType.I32), allocation);
    var capacity = loop.Header.AppendPhi(new IrPhi(IrType.Ptr));
    capacity.AddIncoming(new IrNullPtr(), loop.Preheader);
    var result = CarryCapacity(loop, branching, capacity, allocation, reuse, [value]);
    var length = print.Parent!.InsertBefore(new IrCall(IrType.I32, len, [result]), print);
    ReplacePrintWithView(module, print, result, length, file);
    allocation.EraseFromParent();
    loop.Exit.InsertBefore(new IrCall(IrType.Void, free, [capacity]), exitAnchor);
    return true;
  }

  /// <summary>A changing count may use a capacity descriptor, never as the logical string itself.</summary>
  private static bool ReuseCapacity(IrModule module, CountedLoop loop, IrCall allocation, IrCall print,
      IrValue request, IrValue character, IrInstruction exitAnchor, bool file, List<IrBasicBlock>? branching) {
    var reuse = Declare(module, "rt_str_reuse_fill", IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I32);
    var free = Declare(module, "rt_str_free", IrType.Void, IrType.Ptr);
    var capacity = loop.Header.AppendPhi(new IrPhi(IrType.Ptr));
    capacity.AddIncoming(new IrNullPtr(), loop.Preheader);
    var result = CarryCapacity(loop, branching, capacity, allocation, reuse, [request, character]);

    var zero = IrBuilder.ConstI32(0);
    var positive = print.Parent!.InsertBefore(new IrCmp(IrCmpPred.Sgt, request, zero), print);
    var logicalLength = print.Parent!.InsertBefore(new IrSelect(positive, request, zero), print);
    ReplacePrintWithView(module, print, result, logicalLength, file);
    allocation.EraseFromParent();
    loop.Exit.InsertBefore(new IrCall(IrType.Void, free, [capacity]), exitAnchor);
    return true;
  }

  private static IrCall CarryCapacity(CountedLoop loop, List<IrBasicBlock>? branching,
      IrPhi capacity, IrCall allocation, IrFunction reuse, IReadOnlyList<IrValue> arguments) {
    if (branching is not null)
      return CarryConditionalCapacity(loop, branching, capacity, allocation, reuse, arguments);
    var result = allocation.Parent!.InsertBefore(new IrCall(IrType.Ptr, reuse, [capacity, .. arguments]), allocation);
    capacity.AddIncoming(result, loop.Latch);
    return result;
  }

  private static IrCall CarryConditionalCapacity(CountedLoop loop, List<IrBasicBlock> blocks,
      IrPhi capacity, IrCall allocation, IrFunction reuse, IReadOnlyList<IrValue> arguments) {
    var outgoing = new Dictionary<IrBasicBlock, IrValue>(ReferenceEqualityComparer.Instance) {
      [loop.Header] = capacity,
    };
    IrCall? result = null;
    foreach (var block in blocks) {
      var predecessors = block.Predecessors.ToList();
      IrValue incoming = outgoing[predecessors[0]];
      if (predecessors.Any(predecessor => !ReferenceEquals(outgoing[predecessor], incoming))) {
        var join = block.AppendPhi(new IrPhi(IrType.Ptr));
        foreach (var predecessor in predecessors)
          join.AddIncoming(outgoing[predecessor], predecessor);
        incoming = join;
      }
      if (ReferenceEquals(block, allocation.Parent)) {
        result = block.InsertBefore(new IrCall(IrType.Ptr, reuse, [incoming, .. arguments]), allocation);
        incoming = result;
      }
      outgoing[block] = incoming;
    }
    capacity.AddIncoming(outgoing[loop.Latch], loop.Latch);
    return result!;
  }

  private static bool SameFile(IrValue left, IrValue right)
    => ReferenceEquals(left, right) || left is IrConstantInt a && right is IrConstantInt b && a.Value == b.Value;

  private static void ReplacePrintWithView(IrModule module, IrCall print, IrValue handle,
      IrValue length, bool file) {
    var view = file
      ? Declare(module, "rt_fprint_strview", IrType.Void, IrType.I32, IrType.Ptr, IrType.I32, IrType.I32)
      : Declare(module, "rt_print_strview", IrType.Void, IrType.Ptr, IrType.I32, IrType.I32);
    IrValue[] arguments = file
      ? [print.GetOperand(1), handle, IrBuilder.ConstI32(1), length]
      : [handle, IrBuilder.ConstI32(1), length];
    print.Parent!.InsertBefore(new IrCall(IrType.Void, view, arguments), print);
    print.EraseFromParent();
  }

  private static bool IsWordCount(IrValue value, CountedLoop loop) {
    if (value is IrCast { Op: IrCastOp.SExt, Value.Type.IsInteger: true } cast && cast.Value.Type.Bits <= 16)
      value = cast.Value;
    if (!ReferenceEquals(value, loop.Counter) || !loop.TryConstantProgression(out var start, out var step))
      return false;
    // A progression entirely within the signed-word range cannot wrap at the counter's width.
    try {
      var last = checked(start.Value + checked(step.Value * (loop.Trips - 1)));
      var max = (1L << (Math.Min(loop.Counter.Type.Bits, 16) - 1)) - 1;
      return start.Value >= 0 && start.Value <= max && last >= 0 && last <= max;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool IsSafeBeforeFill(IrInstruction instruction)
    => instruction is IrPhi or IrBr
      or IrCast { Type.IsInteger: true, Value.Type.IsInteger: true }
      or IrBinary { Type.IsInteger: true, Op: IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.And
        or IrBinaryOp.Or or IrBinaryOp.Xor };

  private static IrFunction Declare(IrModule module, string name, IrType result, params IrType[] parameters)
    => module.FindFunction(name) ?? module.AddFunction(new IrFunction(name, result,
      parameters.Select((type, index) => new IrArgument(type, index))));

  /// <summary>Retains one immutable owned handle while all readers continue to borrow it in place.</summary>
  private static bool TryReuseString(CountedLoop loop, List<IrInstruction> body, List<IrCall> calls,
      IrBr preBranch) {
    var allocation = body.FirstOrDefault(instruction => instruction is not (IrPhi or IrBr)) as IrCall;
    if (allocation is null || !IsInvariantStringConstructor(allocation, loop, body))
      return false;
    var frees = calls.Where(call => IsCall(call, "rt_str_free", 1)).ToList();
    if (frees is not [var free] || !ReferenceEquals(free.GetOperand(1), allocation))
      return false;

    var live = false;
    foreach (var instruction in body) {
      if (ReferenceEquals(instruction, allocation)) {
        live = true;
        continue;
      }
      if (ReferenceEquals(instruction, free)) {
        live = false;
        continue;
      }
      if (instruction is IrCall call && (!live || !IsStringBorrow(call, allocation)))
        return false;
    }
    if (allocation.Users.Any(user => !ReferenceEquals(user, free)
          && (user is not IrCall call || !calls.Any(candidate => ReferenceEquals(candidate, call)) || !IsStringBorrow(call, allocation))))
      return false;

    var exitAnchor = loop.Exit.Instructions.FirstOrDefault(instruction => instruction is not IrPhi);
    if (exitAnchor is null)
      return false;
    allocation.Parent!.Remove(allocation);
    loop.Preheader.InsertBefore(allocation, preBranch);
    free.Parent!.Remove(free);
    loop.Exit.InsertBefore(free, exitAnchor);
    return true;
  }

  private static bool IsInvariantStringConstructor(IrCall call, CountedLoop loop,
      List<IrInstruction> body) {
    if (!Equals(call.Type, IrType.Ptr) || call.Callee is not IrFunction { IsDeclaration: true } callee)
      return false;
    bool Invariant(IrValue value) => value is not IrInstruction instruction
      || instruction.Parent is { } block && !loop.Region.Contains(block);

    return callee.Name switch {
      "rt_str_chr" or "rt_str_space" when call.ArgCount == 1
        => call.GetOperand(1).Type.IsInteger && Invariant(call.GetOperand(1)),
      "rt_str_string" when call.ArgCount == 2
        => call.GetOperand(1).Type.IsInteger && call.GetOperand(2).Type.IsInteger
          && Invariant(call.GetOperand(1)) && Invariant(call.GetOperand(2)),
      "rt_str_dup" when call.ArgCount == 1
        => Equals(call.GetOperand(1).Type, IrType.Ptr) && Invariant(call.GetOperand(1))
          && !body.Any(instruction => instruction is IrStore),
      "rt_str_const" when call.ArgCount == 2
        => call.GetOperand(1) is IrGlobalVariable { Bytes: { } bytes }
          && call.GetOperand(2) is IrConstantInt length && length.Value >= 0 && length.Value <= bytes.Length
          && !body.Any(instruction => instruction is IrStore),
      _ => false,
    };
  }

  private static bool IsStringBorrow(IrCall call, IrCall allocation)
    => (IsCall(call, "rt_str_len_borrow", 1) || IsCall(call, "rt_print_strview", 3))
      && ReferenceEquals(call.GetOperand(1), allocation)
      && (call.ArgCount == 1 || (!ReferenceEquals(call.GetOperand(2), allocation)
        && !ReferenceEquals(call.GetOperand(3), allocation)));

  private static bool IsCall(IrCall call, string name, int arguments)
    => call.Callee is IrFunction { IsDeclaration: true } callee && callee.Name == name && call.ArgCount == arguments;

  /// <summary>
  /// Resolves the small pure integer expression family REDIM lowering uses for constant bounds and
  /// offsets. This is not a second general constant folder: it recursively supplies constant operands
  /// to the shared <see cref="IrConstFold"/> rules, so wrapping, cast and invalid-operation semantics
  /// stay identical.
  /// </summary>
  private static bool TryConstantInteger(IrValue value, out long constant) {
    switch (value) {
      case IrConstantInt immediate:
        constant = immediate.Value;
        return true;

      case IrBinary { Type.IsInteger: true } binary
          when TryConstantInteger(binary.Lhs, out var left) && TryConstantInteger(binary.Rhs, out var right): {
        var candidate = new IrBinary(binary.Op,
          new IrConstantInt(binary.Lhs.Type, left), new IrConstantInt(binary.Rhs.Type, right));
        var folded = IrConstFold.TryFold(candidate) as IrConstantInt;
        candidate.DropOperandUses();
        if (folded is not null) {
          constant = folded.Value;
          return true;
        }
        break;
      }

      case IrCast { Type.IsInteger: true } cast when TryConstantInteger(cast.Value, out var operand): {
        var candidate = new IrCast(cast.Op, new IrConstantInt(cast.Value.Type, operand), cast.Type);
        var folded = IrConstFold.TryFold(candidate) as IrConstantInt;
        candidate.DropOperandUses();
        if (folded is not null) {
          constant = folded.Value;
          return true;
        }
        break;
      }
    }

    constant = 0;
    return false;
  }

  /// <summary>
  /// Proves the allocation address cannot survive an iteration or be observed as an identity. Derived
  /// byte/element addresses may only feed more GEPs or direct loads/stores; the sole call user is the
  /// matching free. Keeping every such user between allocation and free also rejects use-after-free
  /// shapes rather than turning an already-invalid lifetime into a different one.
  /// </summary>
  private static bool PrivateWithinLifetime(IrCall allocation, IrCall free,
      Dictionary<IrInstruction, int> positions, int allocationIndex, int freeIndex) {
    var queue = new Queue<IrValue>([allocation]);
    var seen = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);

    while (queue.Count > 0) {
      var value = queue.Dequeue();
      if (!seen.Add(value))
        continue;

      foreach (var user in value.Users) {
        if (ReferenceEquals(user, free)) {
          if (!ReferenceEquals(value, allocation) || !ReferenceEquals(free.GetOperand(1), allocation))
            return false;
          continue;
        }
        if (!positions.TryGetValue(user, out var at)
            || at <= allocationIndex || at >= freeIndex)
          return false;

        switch (user) {
          case IrGep gep when ReferenceEquals(gep.BasePtr, value):
            queue.Enqueue(gep);
            break;
          case IrLoad load when ReferenceEquals(load.Pointer, value):
            break;
          case IrStore store when ReferenceEquals(store.Pointer, value) && !ReferenceEquals(store.Value, value):
            break;
          default:
            return false;                    // call/return/store-as-value/cast/compare => escape or identity use
        }
      }
    }
    return true;
  }

  /// <summary>
  /// Fresh <c>rt_arr_alloc</c> storage is zeroed. Reuse is equivalent when each load sees bytes written
  /// earlier in the SAME iteration. Stores whose address cannot be resolved are harmless by themselves
  /// but cannot establish coverage for a later read.
  /// </summary>
  private static bool ReadsSeeCurrentIterationWrites(IrCall allocation, List<IrInstruction> body,
      int allocationIndex, int freeIndex, long allocationBytes, bool pointerElements) {
    var written = new List<(long Start, long End)>();

    for (var i = allocationIndex + 1; i < freeIndex; ++i)
      if (!TrackCoverage(allocation, body[i], allocationBytes, written, pointerElements))
        return false;
    return true;
  }

  private static bool TrackCoverage(IrCall allocation, IrInstruction instruction, long allocationBytes,
      List<(long Start, long End)> written, bool pointerElements) {
    switch (instruction) {
      case IrStore store when DerivedFrom(store.Pointer, allocation):
        if (TryRange(store.Pointer, store.Value.Type, allocation, allocationBytes, pointerElements, out var stored))
          AddCoverage(written, stored);
        else if (pointerElements)
          return false;
        break;
      case IrLoad load when DerivedFrom(load.Pointer, allocation):
        if (!TryRange(load.Pointer, load.Type, allocation, allocationBytes, pointerElements, out var read)
            || !Covered(written, read))
          return false;
        break;
    }
    return true;
  }

  private static bool DerivedFrom(IrValue pointer, IrCall allocation) {
    var at = pointer;
    while (at is IrGep gep)
      at = gep.BasePtr;
    return ReferenceEquals(at, allocation);
  }

  private static bool TryRange(IrValue pointer, IrType valueType, IrCall allocation, long allocationBytes,
      bool pointerElements, out (long Start, long End) range) {
    range = default;
    var width = 1;
    if (pointerElements ? !Equals(valueType, IrType.Ptr) : !TryStorageBytes(valueType, out width))
      return false;
    if (!TryOffset(pointer, allocation, pointerElements, out var offset))
      return false;
    try {
      var end = checked(offset + width);
      if (offset < 0 || end > allocationBytes)
        return false;
      range = (offset, end);
      return true;
    } catch (OverflowException) {
      return false;
    }
  }

  private static bool TryOffset(IrValue pointer, IrCall allocation, bool pointerElements, out long offset) {
    if (ReferenceEquals(pointer, allocation)) {
      offset = 0;
      return true;
    }
    if (pointer is not IrGep gep || !TryConstantInteger(gep.ByteOffset, out var displacement)
        || !TryOffset(gep.BasePtr, allocation, pointerElements, out var baseOffset)) {
      offset = 0;
      return false;
    }

    var scale = 1;
    if (pointerElements
        ? (gep.ElementType is null ? displacement != 0 : !Equals(gep.ElementType, IrType.Ptr))
        : gep.ElementType is { } element && !TryStorageBytes(element, out scale)) {
      offset = 0;
      return false;
    }
    try {
      offset = checked(baseOffset + checked(displacement * scale));
      return true;
    } catch (OverflowException) {
      offset = 0;
      return false;
    }
  }

  private static bool TryStorageBytes(IrType type, out int bytes) {
    if ((type.IsInteger || type.IsFloat) && type.Bits >= 8 && type.Bits % 8 == 0) {
      bytes = type.Bits / 8;
      return true;
    }
    bytes = 0;                                 // pointer width is target-dependent; this pass is target-neutral
    return false;
  }

  private static void AddCoverage(List<(long Start, long End)> ranges, (long Start, long End) added) {
    var start = added.Start;
    var end = added.End;
    for (var i = ranges.Count - 1; i >= 0; --i) {
      var current = ranges[i];
      if (current.End < start || end < current.Start)
        continue;
      start = Math.Min(start, current.Start);
      end = Math.Max(end, current.End);
      ranges.RemoveAt(i);
    }
    ranges.Add((start, end));
  }

  private static bool Covered(List<(long Start, long End)> ranges, (long Start, long End) required)
    => ranges.Any(range => range.Start <= required.Start && range.End >= required.End);
}
