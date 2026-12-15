using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0334/O0335 — recognizes a counted linear search over a read-only constant integer table. A
/// strictly sorted unique table becomes a balanced binary-search CFG; other unique sets use a verified
/// data hash or an <see cref="IrSwitch"/>. Literal string comparison chains also use verified hashing.
/// </summary>
public static class StaticSearchRecognition {

  private const int _MIN_BINARY_KEYS = 8;
  private const int _MIN_STATIC_KEYS = 4;

  private sealed record SearchPayload(IrGlobalVariable Table, IrGep Address, IrLoad Load, long[] Values);
  private sealed record SearchResult(IrBasicBlock Exit, IrType Type, IrPhi? Phi, IrValue? FailureValue,
    SearchPayload? Payload, IrBasicBlock? PreservedHit = null, IrPhi? IndexPhi = null,
    HashSet<IrBasicBlock>? HitRegion = null, IReadOnlyList<(IrPhi Phi, IrValue Failure)>? ExitPhis = null);
  private sealed record Search(IrValue Key, IrGlobalVariable Table, long[] Keys, bool Unsigned, SearchResult Result);

  /// <summary>Rewrites recognized searches; returns the number replaced.</summary>
  public static int Run(IrModule module) => Run(module, null);

  /// <summary>Rewrites searches using the actual target's data-hash cost estimate.</summary>
  public static int Run(IrModule module, TargetCost? targetCost) {
    ArgumentNullException.ThrowIfNull(module);
    var cost = targetCost ?? new TargetCost(CpuTier.I8086, CostObjective.Speed);
    var rewritten = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList()) {
        if (header.Parent is null || CountedLoop.Match(function, header) is not { } loop
            || !TryMatch(function, loop, out var search))
          continue;
        Rewrite(module, function, loop, search, cost);
        ++rewritten;
      }
    }
    return rewritten + StringPerfectHash.Run(module);
  }

  private static bool TryMatch(IrFunction function, CountedLoop loop, out Search search) {
    search = null!;
    if (loop.Preheader.Terminator is not IrBr preBranch || !ReferenceEquals(preBranch.Target, loop.Header)
        || loop.Counter.IncomingFrom(loop.Preheader) is not IrConstantInt { IsZero: true }
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary { Op: IrBinaryOp.Add } next
        || !ReferenceEquals(next.Lhs, loop.Counter) || next.Rhs is not IrConstantInt { Value: 1 }
        || !HasSingleEntry(loop) || loop.Region.Overlaps(function.AddressTakenBlocks()))
      return false;

    foreach (var block in loop.Region) {
      if (block.Terminator is not IrCondBr branch || ReferenceEquals(branch, loop.Header.Terminator)
          || branch.Condition is not IrCmp { Pred: IrCmpPred.Eq or IrCmpPred.Ne } comparison)
        continue;
      if (!TryLoadAndKey(comparison, loop.Counter, out var table, out var gep, out var load, out var key)
          || key is IrInstruction { Parent: { } keyBlock } && loop.Region.Contains(keyBlock)
          || table.Bytes is null || table.Count != loop.Trips || !ReadOnly(table)
          || !TryKeys(table, out var keys) || keys.Length < _MIN_STATIC_KEYS || keys.Distinct().Count() != keys.Length)
        continue;

      var equalMeansFound = comparison.Pred == IrCmpPred.Eq;
      var found = equalMeansFound ? branch.IfTrue : branch.IfFalse;
      var miss = equalMeansFound ? branch.IfFalse : branch.IfTrue;
      if ((!TryResultShape(function, loop, found, out var result)
          && !TryPreservedResult(loop, found, out result)) || !HasSearchPaths(loop, block, found, miss, result.HitRegion))
        continue;

      var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) {
        loop.Counter, loop.Test, next, gep, load, comparison, branch, found.Terminator!,
      };
      foreach (var regionBlock in loop.Region)
        if (regionBlock.Terminator is { } terminator)
          allowed.Add(terminator);
      if (result.Payload is { } payload) {
        allowed.Add(payload.Address);
        allowed.Add(payload.Load);
      }
      if (result.HitRegion is { } hitRegion)
        allowed.UnionWith(hitRegion.SelectMany(hit => hit.Instructions));
      if (loop.Region.SelectMany(regionBlock => regionBlock.Instructions).Any(instruction => !allowed.Contains(instruction)))
        continue;
      if (loop.Region.Where(regionBlock => result.HitRegion?.Contains(regionBlock) != true)
          .SelectMany(regionBlock => regionBlock.Instructions).Any(instruction =>
            instruction.Users.Any(user => user.Parent is not null
              && (!loop.Region.Contains(user.Parent) && !ReferenceEquals(user, result.Phi)
                || result.HitRegion?.Contains(user.Parent) == true
                  && !ReferenceEquals(instruction, loop.Counter)))))
        continue;

      search = new(key, table, keys, table.ValueType.IsUnsigned, result);
      return true;
    }
    return false;
  }

  private static bool TryResultShape(IrFunction function, CountedLoop loop, IrBasicBlock found, out SearchResult result) {
    result = null!;
    if (found.Terminator is IrRet { HasValue: true, Value: { } returned }
        && !loop.Exit.Phis.Any() && loop.Exit.Terminator is IrRet { HasValue: true }
        && function.ReturnType.SameStorage(returned.Type)
        && TryPayload(loop, found, returned, out var directPayload)) {
      result = new(loop.Exit, returned.Type, null, null, directPayload);
      return true;
    }

    var phis = loop.Exit.Phis.ToList();
    if (found.Terminator is not IrBr foundBranch || !ReferenceEquals(foundBranch.Target, loop.Exit)
        || phis is not [var resultPhi]
        || resultPhi.IncomingFrom(found) is not { } foundValue || !resultPhi.Type.SameStorage(foundValue.Type)
        || !TryPayload(loop, found, foundValue, out var payload)
        || resultPhi.IncomingFrom(loop.Header) is not { } failure
        || failure is IrInstruction { Parent: { } failureBlock } && loop.Region.Contains(failureBlock))
      return false;

    result = new(loop.Exit, resultPhi.Type, resultPhi, failure, payload);
    return true;
  }

  private static bool TryPreservedResult(CountedLoop loop, IrBasicBlock found, out SearchResult result) {
    result = null!;
    if (found.Phis.Any() || found.Predecessors.Count() != 1)
      return false;

    // A hit may perform arbitrary record operations. Keep its single-entry CFG rather than
    // duplicating those operations per key. A path back into the search is not a continuation.
    var region = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<IrBasicBlock>([found]);
    while (pending.TryPop(out var block)) {
      if (ReferenceEquals(block, loop.Exit) || !region.Add(block))
        continue;
      if (!loop.Region.Contains(block) || ReferenceEquals(block, loop.Header)
          || ReferenceEquals(block, loop.Latch) || block.Terminator is not (IrRet or IrBr or IrCondBr or IrSwitch))
        return false;
      foreach (var successor in block.Successors)
        pending.Push(successor);
    }

    var instructions = region.SelectMany(block => block.Instructions).ToArray();
    if (!instructions.OfType<IrGep>().Any()
        || !instructions.OfType<IrBinary>().Any(binary => binary.Operands.Contains(loop.Counter)))
      return false;

    var exitPhis = new List<(IrPhi Phi, IrValue Failure)>();
    foreach (var phi in loop.Exit.Phis) {
      if (phi.IncomingFrom(loop.Header) is not { } failure
          || failure is IrInstruction { Parent: { } definition } && loop.Region.Contains(definition))
        return false;
      exitPhis.Add((phi, failure));
    }

    result = new(loop.Exit, loop.Counter.Type, null, null, null, found, HitRegion: region, ExitPhis: exitPhis);
    return true;
  }

  private static bool TryPayload(CountedLoop loop, IrBasicBlock found, IrValue value, out SearchPayload? payload) {
    payload = null;
    if (ReferenceEquals(value, loop.Counter))
      return true;

    if (value is not IrLoad { Pointer: IrGep address } load || !ReferenceEquals(load.Parent, found)
        || !ReferenceEquals(address.Parent, found) || address.BasePtr is not IrGlobalVariable table
        || !ReferenceEquals(address.ByteOffset, loop.Counter) || address.ElementType is null
        || !address.ElementType.SameStorage(table.ValueType) || !load.Type.SameStorage(table.ValueType)
        || table.Count != loop.Trips || !ReadOnly(table) || !TryKeys(table, out var values))
      return false;

    payload = new(table, address, load, values);
    return true;
  }

  private static bool HasSingleEntry(CountedLoop loop) {
    foreach (var block in loop.Region) {
      if (ReferenceEquals(block, loop.Header))
        continue;
      if (block.Predecessors.Any(predecessor => !loop.Region.Contains(predecessor)))
        return false;
    }
    return true;
  }

  private static bool HasSearchPaths(CountedLoop loop, IrBasicBlock comparison, IrBasicBlock found,
      IrBasicBlock miss, HashSet<IrBasicBlock>? hitRegion) {
    if (loop.Header.Terminator is not IrCondBr header
        || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, loop.Header)
        || !loop.Region.Contains(found))
      return false;

    var visited = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) { loop.Header, found };
    if (hitRegion is not null)
      visited.UnionWith(hitRegion);
    return Follow(header.IfTrue, comparison) && Follow(miss, loop.Latch) && visited.SetEquals(loop.Region);

    bool Follow(IrBasicBlock current, IrBasicBlock target) {
      while (loop.Region.Contains(current) && visited.Add(current)) {
        if (ReferenceEquals(current, target))
          return true;
        if (current.Terminator is not IrBr forward)
          return false;
        current = forward.Target;
      }
      return false;
    }
  }

  private static bool TryLoadAndKey(IrCmp comparison, IrPhi counter, out IrGlobalVariable table,
      out IrGep gep, out IrLoad load, out IrValue key) {
    IrValue candidateLoad;
    IrValue candidateKey;
    if (comparison.Lhs is IrLoad) {
      candidateLoad = comparison.Lhs;
      candidateKey = comparison.Rhs;
    } else if (comparison.Rhs is IrLoad) {
      candidateLoad = comparison.Rhs;
      candidateKey = comparison.Lhs;
    } else {
      table = null!;
      gep = null!;
      load = null!;
      key = null!;
      return false;
    }

    if (candidateLoad is not IrLoad read || read.Pointer is not IrGep indexed
        || indexed.BasePtr is not IrGlobalVariable global || !ReferenceEquals(indexed.ByteOffset, counter)
        || indexed.ElementType is null || !indexed.ElementType.SameStorage(global.ValueType)
        || !read.Type.SameStorage(global.ValueType) || !candidateKey.Type.SameStorage(global.ValueType)) {
      table = null!;
      gep = null!;
      load = null!;
      key = null!;
      return false;
    }
    table = global;
    gep = indexed;
    load = read;
    key = candidateKey;
    return true;
  }

  private static bool ReadOnly(IrGlobalVariable table) {
    foreach (var user in table.Users) {
      if (user is not IrGep gep || !ReferenceEquals(gep.BasePtr, table))
        return false;
      foreach (var indexed in gep.Users)
        if (indexed is not IrLoad { IsDeviceRead: false } load || !ReferenceEquals(load.Pointer, gep))
          return false;
    }
    return true;
  }

  private static bool TryKeys(IrGlobalVariable table, out long[] keys) {
    keys = [];
    if (table.Bytes is not { } bytes || table.ValueType.Kind != IrTypeKind.Int)
      return false;
    var width = table.ValueType.Bits / 8;
    if (width is not (1 or 2) || bytes.Length != table.Count * width)
      return false;

    keys = new long[table.Count];
    for (var i = 0; i < keys.Length; ++i) {
      var pattern = width == 1 ? bytes[i] : bytes[i * 2] | (bytes[i * 2 + 1] << 8);
      keys[i] = table.ValueType.IsUnsigned ? pattern : Signed(pattern, table.ValueType.Bits);
    }
    return true;
  }

  private static void Rewrite(IrModule module, IrFunction function, CountedLoop loop, Search search, TargetCost cost) {
    if (search.Result.PreservedHit is { } preserved) {
      var phi = preserved.AppendPhi(new IrPhi(loop.Counter.Type));
      foreach (var user in loop.Counter.Users.Where(user => user.Parent is not null && search.Result.HitRegion!.Contains(user.Parent)).ToArray())
        user.ReplaceOperand(loop.Counter, phi);
      search = search with { Result = search.Result with { IndexPhi = phi } };
    }
    var failure = Failure(function, search.Result);
    if (StrictlySorted(search.Keys) && search.Keys.Length >= _MIN_BINARY_KEYS) {
      var root = BuildBinary(function, failure, search, 0, search.Keys.Length - 1);
      ((IrBr)loop.Preheader.Terminator!).Target = root;
    } else if (loop.Counter.Type.Bits == 16 && DataPerfectHash.TryCreate(search.Keys, search.Key.Type.Bits) is { } plan
        && cost.PreferDataPerfectHash(search.Keys.Length, plan.Indices.Length, plan.Shift)) {
      BuildDataHash(module, function, loop.Preheader, failure, search, loop.Counter.Type, plan);
    } else {
      var dispatchKey = DispatchKey(loop.Preheader, search);
      var dispatch = new IrSwitch(dispatchKey, failure);
      for (var i = 0; i < search.Keys.Length; ++i)
        dispatch.AddCase(search.Keys[i], Hit(function, search.Result, i));
      loop.Preheader.Terminator!.EraseFromParent();
      loop.Preheader.Append(dispatch);
    }

    if (search.Result.Phi is { } resultPhi)
      foreach (var block in loop.Region)
        resultPhi.RemoveIncoming(block);
    if (search.Result.ExitPhis is { } exitPhis)
      foreach (var (phi, _) in exitPhis)
        phi.RemoveIncoming(loop.Header);
    foreach (var block in loop.Region.ToList())
      if (search.Result.HitRegion?.Contains(block) != true)
        function.RemoveBlock(block);
  }

  private static void BuildDataHash(IrModule module, IrFunction function, IrBasicBlock preheader,
      IrBasicBlock failure, Search search, IrType indexType, DataPerfectHash plan) {
    var ordinal = module.Globals.Count;
    string name;
    do
      name = $".datahash.{ordinal++}";
    while (module.FindGlobal(name) is not null);
    var indices = module.AddGlobal(new IrGlobalVariable(name, IrType.U8) {
      Bytes = plan.Indices,
      Count = plan.Indices.Length,
      IsZeroInitialized = false,
    });

    var anchor = preheader.Terminator!;
    var key = DispatchKey(preheader, search);
    if (plan.Shift != 0)
      key = preheader.InsertBefore(new IrBinary(IrBinaryOp.LShr, key,
        new IrConstantInt(key.Type, plan.Shift)), anchor);
    var slot = preheader.InsertBefore(new IrBinary(IrBinaryOp.And, key,
      new IrConstantInt(key.Type, plan.Indices.Length - 1)), anchor);
    var address = preheader.InsertBefore(new IrGep(indices, slot, IrType.U8), anchor);
    var indexByte = preheader.InsertBefore(new IrLoad(IrType.U8, address), anchor);
    var index = preheader.InsertBefore(new IrCast(IrCastOp.ZExt, indexByte, indexType), anchor);

    // Empty slots point at index zero. Every index is in bounds, but even an occupied
    // slot is only a candidate: the complete original key must match.
    var original = preheader.InsertBefore(new IrGep(search.Table, index, search.Table.ValueType), anchor);
    var candidate = preheader.InsertBefore(new IrLoad(search.Table.ValueType, original), anchor);
    var equal = preheader.InsertBefore(new IrCmp(IrCmpPred.Eq, candidate, search.Key), anchor);
    var hit = function.CreateBlock($"search.hash.hit.{function.Blocks.Count}");
    IrValue resultValue = index;
    if (search.Result.Payload is { } payload) {
      var field = hit.Append(new IrGep(payload.Table, index, payload.Table.ValueType));
      resultValue = hit.Append(new IrLoad(search.Result.Type, field));
    }
    EmitHit(hit, search.Result, resultValue);
    anchor.EraseFromParent();
    preheader.Append(new IrCondBr(equal, hit, failure));
  }

  /// <summary>
  /// The x86 dispatch selector operates on word/dword switch subjects. A byte search therefore widens
  /// its raw key pattern before forming the switch so O0335 can actually reach the perfect-hash path.
  /// The table type defines the extension: equality on the original byte only compared the pattern, and
  /// the table's signedness is what gave that pattern its case value in <see cref="TryKeys"/>.
  /// </summary>
  private static IrValue DispatchKey(IrBasicBlock preheader, Search search) {
    if (search.Key.Type.Bits != 8)
      return search.Key;
    var type = search.Unsigned ? IrType.U16 : IrType.I16;
    return preheader.InsertBefore(
      new IrCast(search.Unsigned ? IrCastOp.ZExt : IrCastOp.SExt, search.Key, type),
      preheader.Terminator!);
  }

  private static IrBasicBlock Failure(IrFunction function, SearchResult result) {
    if (result.Phi is null && result.ExitPhis is not { Count: > 0 })
      return result.Exit;
    var block = function.CreateBlock($"search.fail.{function.Blocks.Count}");
    block.Append(new IrBr(result.Exit));
    result.Phi?.AddIncoming(result.FailureValue!, block);
    if (result.ExitPhis is { } exitPhis)
      foreach (var (phi, value) in exitPhis)
        phi.AddIncoming(value, block);
    return block;
  }

  private static IrBasicBlock BuildBinary(IrFunction function, IrBasicBlock failure, Search search, int lo, int hi) {
    if (lo > hi)
      return failure;
    var mid = lo + ((hi - lo) >> 1);
    var node = function.CreateBlock($"bsearch.{mid}");
    var order = function.CreateBlock($"bsearch.order.{mid}");
    var constant = new IrConstantInt(search.Key.Type, search.Keys[mid]);
    var equal = node.Append(new IrCmp(IrCmpPred.Eq, search.Key, constant));
    node.Append(new IrCondBr(equal, Hit(function, search.Result, mid), order));
    var less = order.Append(new IrCmp(search.Unsigned ? IrCmpPred.Ult : IrCmpPred.Slt, search.Key, constant));
    order.Append(new IrCondBr(less,
      BuildBinary(function, failure, search, lo, mid - 1),
      BuildBinary(function, failure, search, mid + 1, hi)));
    return node;
  }

  private static IrBasicBlock Hit(IrFunction function, SearchResult result, int index) {
    var block = function.CreateBlock($"search.hit.{index}.{function.Blocks.Count}");
    var value = new IrConstantInt(result.Type, result.Payload is { } payload ? payload.Values[index] : index);
    EmitHit(block, result, value);
    return block;
  }

  private static void EmitHit(IrBasicBlock block, SearchResult result, IrValue value) {
    if (result.PreservedHit is { } preserved) {
      block.Append(new IrBr(preserved));
      result.IndexPhi!.AddIncoming(value, block);
    } else if (result.Phi is { } resultPhi) {
      block.Append(new IrBr(result.Exit));
      resultPhi.AddIncoming(value, block);
    } else
      block.Append(new IrRet(value));
  }

  private static bool StrictlySorted(long[] values) {
    for (var i = 1; i < values.Length; ++i)
      if (values[i - 1] >= values[i])
        return false;
    return true;
  }

  private static long Signed(long pattern, int bits) {
    var sign = 1L << (bits - 1);
    return (pattern ^ sign) - sign;
  }
}
