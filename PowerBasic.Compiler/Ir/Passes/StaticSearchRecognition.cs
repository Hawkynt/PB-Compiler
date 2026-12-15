namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0334/O0335 — recognizes a counted linear search over a read-only constant integer table. A
/// strictly sorted unique table becomes a balanced binary-search CFG; any other unique fixed set
/// becomes an <see cref="IrSwitch"/>, whose target-specific lowering already includes the perfect-hash
/// dispatcher. The switch default is the mandatory verification/failure path.
/// </summary>
public static class StaticSearchRecognition {

  private const int _MIN_BINARY_KEYS = 8;
  private const int _MIN_STATIC_KEYS = 4;

  private sealed record SearchResult(IrBasicBlock Exit, IrType Type, IrPhi? Phi, IrValue? FailureValue);
  private sealed record Search(IrValue Key, long[] Keys, int[] Indices, bool Unsigned, SearchResult Result);

  /// <summary>Rewrites recognized searches; returns the number replaced.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var rewritten = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList()) {
        if (header.Parent is null || CountedLoop.Match(function, header) is not { } loop
            || !TryMatch(function, loop, out var search))
          continue;
        Rewrite(function, loop, search);
        ++rewritten;
      }
    }
    return rewritten;
  }

  private static bool TryMatch(IrFunction function, CountedLoop loop, out Search search) {
    search = null!;
    if (loop.Preheader.Terminator is not IrBr preBranch || !ReferenceEquals(preBranch.Target, loop.Header)
        || !loop.TryConstantProgression(out var start, out var step)
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary next
        || loop.Counter.Type.Bits is not (8 or 16 or 32 or 64)
        || !HasSingleEntry(loop))
      return false;

    foreach (var block in loop.Region) {
      if (block.Terminator is not IrCondBr branch || ReferenceEquals(branch, loop.Header.Terminator)
          || branch.Condition is not IrCmp { Pred: IrCmpPred.Eq or IrCmpPred.Ne } comparison)
        continue;
      if (!TryLoadAndKey(comparison, loop.Counter, out var table, out var gep, out var load, out var key)
          || key is IrInstruction { Parent: { } keyBlock } && loop.Region.Contains(keyBlock)
          || !ReadOnly(table) || !TryKeys(table, loop, start, step, out var keys, out var indices)
          || keys.Length < _MIN_STATIC_KEYS || keys.Distinct().Count() != keys.Length)
        continue;

      var equalMeansFound = comparison.Pred == IrCmpPred.Eq;
      var found = equalMeansFound ? branch.IfTrue : branch.IfFalse;
      var miss = equalMeansFound ? branch.IfFalse : branch.IfTrue;
      if (!ReferenceEquals(miss, loop.Latch) || !loop.Region.Contains(found)
          || !ReferenceEquals(((IrCondBr)loop.Header.Terminator!).IfTrue, block)
          || loop.Latch.Terminator is not IrBr latchBranch || !ReferenceEquals(latchBranch.Target, loop.Header)
          || loop.Region.Count != 4
          || !TryResultShape(function, loop, found, out var result)
          || !HasCanonicalExits(loop, found, result.Phi))
        continue;

      var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) {
        loop.Counter, loop.Test, next, gep, load, comparison, branch, found.Terminator!,
      };
      foreach (var regionBlock in loop.Region)
        if (regionBlock.Terminator is { } terminator)
          allowed.Add(terminator);
      if (loop.Region.SelectMany(regionBlock => regionBlock.Instructions).Any(instruction => !allowed.Contains(instruction)))
        continue;
      if (loop.Region.SelectMany(regionBlock => regionBlock.Instructions).Any(instruction =>
          instruction.Users.Any(user => user.Parent is not null && !loop.Region.Contains(user.Parent)
            && !(ReferenceEquals(instruction, loop.Counter) && ReferenceEquals(user, result.Phi)))))
        continue;

      // Reverse a descending traversal into ascending key order without renumbering its hits.
      if (keys.Length >= _MIN_BINARY_KEYS && StrictlyDescending(keys)) {
        Array.Reverse(keys);
        Array.Reverse(indices);
      }
      search = new(key, keys, indices, table.ValueType.IsUnsigned, result);
      return true;
    }
    return false;
  }

  private static bool TryResultShape(IrFunction function, CountedLoop loop, IrBasicBlock found, out SearchResult result) {
    if (found.Terminator is IrRet { HasValue: true, Value: { } returned }
        && ReferenceEquals(returned, loop.Counter)
        && !loop.Exit.Phis.Any() && loop.Exit.Terminator is IrRet { HasValue: true }
        && function.ReturnType.SameStorage(loop.Counter.Type)) {
      result = new(loop.Exit, loop.Counter.Type, null, null);
      return true;
    }

    var phis = loop.Exit.Phis.ToList();
    if (found.Terminator is not IrBr foundBranch || !ReferenceEquals(foundBranch.Target, loop.Exit)
        || phis is not [var resultPhi] || !resultPhi.Type.SameStorage(loop.Counter.Type)
        || !ReferenceEquals(resultPhi.IncomingFrom(found), loop.Counter)
        || resultPhi.IncomingFrom(loop.Header) is not { } failure
        || failure is IrInstruction { Parent: { } failureBlock } && loop.Region.Contains(failureBlock)) {
      result = null!;
      return false;
    }

    result = new(loop.Exit, resultPhi.Type, resultPhi, failure);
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

  private static bool HasCanonicalExits(CountedLoop loop, IrBasicBlock found, IrPhi? resultPhi) {
    foreach (var block in loop.Region)
      foreach (var successor in block.Successors) {
        if (ReferenceEquals(successor, loop.Exit)) {
          if (!ReferenceEquals(block, loop.Header)
              && !(resultPhi is not null && ReferenceEquals(block, found)))
            return false;
          continue;
        }
        if (!ReferenceEquals(successor, loop.Header) && !loop.Region.Contains(successor))
          return false;
      }
    return true;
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
        || (indexed.ElementType is { } elementType ? !elementType.SameStorage(global.ValueType)
          : global.ValueType.Bits != 8)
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
        if (indexed is not IrLoad load || !ReferenceEquals(load.Pointer, gep))
          return false;
    }
    return true;
  }

  private static bool TryKeys(IrGlobalVariable table, CountedLoop loop, IrConstantInt start,
      IrConstantInt step, out long[] keys, out int[] indices) {
    keys = [];
    indices = [];
    if (table.Bytes is not { } bytes || table.ValueType.Kind != IrTypeKind.Int)
      return false;
    var width = table.ValueType.Bits / 8;
    if (width is not (1 or 2) || bytes.Length != (long)table.Count * width
        || loop.Trips < _MIN_STATIC_KEYS || loop.Trips > table.Count)
      return false;

    // CountedLoop supplies the trip count, but its simulation permits wrapping. A static
    // search needs a stronger proof: every accessed index and the final increment are exact.
    var value = start.Value;
    if (CountedLoop.Truncate(loop.Counter.Type, value) != value
        || CountedLoop.Truncate(loop.Counter.Type, step.Value) != step.Value)
      return false;
    keys = new long[(int)loop.Trips];
    indices = new int[keys.Length];
    for (var i = 0; i < keys.Length; ++i) {
      if (value < 0 || value >= table.Count)
        return false;
      var index = (int)value;
      indices[i] = index;
      var pattern = width == 1 ? bytes[index] : bytes[index * 2] | (bytes[index * 2 + 1] << 8);
      keys[i] = table.ValueType.IsUnsigned ? pattern : Signed(pattern, table.ValueType.Bits);
      if (step.Value > 0 && value > long.MaxValue - step.Value)
        return false;
      // The visited value is nonnegative, so a negative long step cannot underflow.
      value += step.Value;
      if (CountedLoop.Truncate(loop.Counter.Type, value) != value)
        return false;
    }
    return true;
  }

  private static void Rewrite(IrFunction function, CountedLoop loop, Search search) {
    var failure = Failure(function, search.Result);
    if (StrictlySorted(search.Keys) && search.Keys.Length >= _MIN_BINARY_KEYS) {
      var root = BuildBinary(function, failure, search, 0, search.Keys.Length - 1);
      ((IrBr)loop.Preheader.Terminator!).Target = root;
    } else {
      var dispatchKey = DispatchKey(loop.Preheader, search);
      var dispatch = new IrSwitch(dispatchKey, failure);
      for (var i = 0; i < search.Keys.Length; ++i)
        dispatch.AddCase(search.Keys[i], Hit(function, search.Result, search.Indices[i]));
      loop.Preheader.Terminator!.EraseFromParent();
      loop.Preheader.Append(dispatch);
    }

    if (search.Result.Phi is { } resultPhi)
      foreach (var block in loop.Region)
        resultPhi.RemoveIncoming(block);
    foreach (var block in loop.Region.ToList())
      function.RemoveBlock(block);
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
    if (result.Phi is null)
      return result.Exit;
    var block = function.CreateBlock($"search.fail.{function.Blocks.Count}");
    block.Append(new IrBr(result.Exit));
    result.Phi.AddIncoming(result.FailureValue!, block);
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
    node.Append(new IrCondBr(equal, Hit(function, search.Result, search.Indices[mid]), order));
    var less = order.Append(new IrCmp(search.Unsigned ? IrCmpPred.Ult : IrCmpPred.Slt, search.Key, constant));
    order.Append(new IrCondBr(less,
      BuildBinary(function, failure, search, lo, mid - 1),
      BuildBinary(function, failure, search, mid + 1, hi)));
    return node;
  }

  private static IrBasicBlock Hit(IrFunction function, SearchResult result, int index) {
    var block = function.CreateBlock($"search.hit.{index}.{function.Blocks.Count}");
    var value = new IrConstantInt(result.Type, index);
    if (result.Phi is { } resultPhi) {
      block.Append(new IrBr(result.Exit));
      resultPhi.AddIncoming(value, block);
    } else
      block.Append(new IrRet(value));
    return block;
  }

  private static bool StrictlySorted(long[] values) {
    for (var i = 1; i < values.Length; ++i)
      if (values[i - 1] >= values[i])
        return false;
    return true;
  }

  private static bool StrictlyDescending(long[] values) {
    for (var i = 1; i < values.Length; ++i)
      if (values[i - 1] <= values[i])
        return false;
    return true;
  }

  private static long Signed(long pattern, int bits) {
    var sign = 1L << (bits - 1);
    return (pattern ^ sign) - sign;
  }
}
