namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0334/O0335 — recognizes a counted linear search over a read-only constant integer table. A
/// strictly sorted unique table becomes a balanced binary-search CFG; any other fixed set
/// becomes an <see cref="IrSwitch"/>, whose target-specific lowering already includes the perfect-hash
/// dispatcher. The switch default is the mandatory verification/failure path.
/// </summary>
public static partial class StaticSearchRecognition {

  private const int _MIN_BINARY_KEYS = 8;
  private const int _MIN_STATIC_KEYS = 4;

  private sealed record SearchResult(IrBasicBlock Exit, IrType Type, IrPhi? Phi, IrValue? FailureValue);
  private sealed record Search(IrValue Key, long[] Keys, bool Unsigned, SearchResult Result);
  private sealed record SearchShape(IrValue Storage, IrType Element, IrValue Key, SearchResult Result);

  /// <summary>Rewrites recognized searches; returns the number replaced.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    var rewritten = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList()) {
        if (header.Parent is null || CountedLoop.Match(function, header) is not { } loop
            || !TryMatch(function, loop, out var shape))
          continue;
        if (shape.Storage is IrGlobalVariable table && ReadOnly(table)
            && TryKeys(table, out var keys) && keys.Distinct().Count() >= _MIN_STATIC_KEYS)
          Rewrite(function, loop, new(shape.Key, keys, table.ValueType.IsUnsigned, shape.Result));
        else if (CanUseRuntimeScan(loop, shape))
          RewriteRuntimeScan(module, function, loop, shape);
        else
          continue;
        ++rewritten;
      }
    }
    return rewritten;
  }

  private static bool TryMatch(IrFunction function, CountedLoop loop, out SearchShape search) {
    search = null!;
    if (loop.Preheader.Terminator is not IrBr preBranch || !ReferenceEquals(preBranch.Target, loop.Header)
        || loop.Counter.IncomingFrom(loop.Preheader) is not IrConstantInt { IsZero: true }
        || loop.Counter.IncomingFrom(loop.Latch) is not IrBinary { Op: IrBinaryOp.Add } next
        || !ReferenceEquals(next.Lhs, loop.Counter) || next.Rhs is not IrConstantInt { Value: 1 }
        || !HasSingleEntry(loop) || loop.Region.Any(function.AddressTakenBlocks().Contains)
        || loop.Region.Any(block => block.IsSourceEmptyLoopHeader))
      return false;

    foreach (var block in loop.Region) {
      if (block.Terminator is not IrCondBr branch || ReferenceEquals(branch, loop.Header.Terminator)
          || branch.Condition is not IrCmp { Pred: IrCmpPred.Eq or IrCmpPred.Ne } comparison)
        continue;
      if (!TryLoadAndKey(comparison, loop.Counter, out var storage, out var element, out var count,
          out var gep, out var load, out var key, out var addressWork)
          || key is IrInstruction { Parent: { } keyBlock } && loop.Region.Contains(keyBlock)
          || count != loop.Trips || load.IsDeviceRead)
        continue;

      var equalMeansFound = comparison.Pred == IrCmpPred.Eq;
      var bridges = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
      if (!loop.TryFollowEmpty(loop.Header, ((IrCondBr)loop.Header.Terminator!).IfTrue, bridges, out var body, out _)
          || !ReferenceEquals(body, block)
          || !loop.TryFollowEmpty(block, equalMeansFound ? branch.IfTrue : branch.IfFalse,
            bridges, out var found, out var hitPred)
          || !loop.TryFollowEmpty(block, equalMeansFound ? branch.IfFalse : branch.IfTrue,
            bridges, out var miss, out _)
          || !ReferenceEquals(miss, loop.Latch)
          || loop.Latch.Terminator is not IrBr back || !ReferenceEquals(back.Target, loop.Header)
          || !TryResultShape(function, loop, found, hitPred, out var result)
          || !HasCanonicalExits(loop, hitPred, result.Phi))
        continue;

      var required = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance) { loop.Header, block, loop.Latch };
      if (!ReferenceEquals(found, loop.Exit))
        required.Add(found);
      if (required.Count != (ReferenceEquals(found, loop.Exit) ? 3 : 4) || required.Overlaps(bridges))
        continue;
      required.UnionWith(bridges);
      if (!loop.Region.SetEquals(required))
        continue;

      var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) {
        loop.Counter, loop.Test, next, gep, load, comparison, branch,
      };
      allowed.UnionWith(addressWork);
      foreach (var regionBlock in loop.Region)
        if (regionBlock.Terminator is { } terminator)
          allowed.Add(terminator);
      if (loop.Region.SelectMany(regionBlock => regionBlock.Instructions).Any(instruction => !allowed.Contains(instruction)))
        continue;
      if (allowed.Any(instruction => !instruction.Type.IsVoid && instruction.Users.Any(user =>
          user.Parent is not { } parent || !loop.Region.Contains(parent)
            && !(ReferenceEquals(instruction, loop.Counter) && ReferenceEquals(user, result.Phi)))))
        continue;

      search = new(storage, element, key, result);
      return true;
    }
    return false;
  }

  private static bool TryResultShape(IrFunction function, CountedLoop loop, IrBasicBlock found,
      IrBasicBlock hitPred, out SearchResult result) {
    if (!ReferenceEquals(found, loop.Exit) && found.Terminator is IrRet { HasValue: true, Value: { } returned }
        && ReferenceEquals(returned, loop.Counter)
        && !loop.Exit.Phis.Any() && loop.Exit.Terminator is IrRet { HasValue: true }
        && function.ReturnType.SameStorage(loop.Counter.Type)) {
      result = new(loop.Exit, loop.Counter.Type, null, null);
      return true;
    }

    var phis = loop.Exit.Phis.ToList();
    if (!ReferenceEquals(found, loop.Exit)
        || phis is not [var resultPhi] || !resultPhi.Type.SameStorage(loop.Counter.Type)
        || !ReferenceEquals(resultPhi.IncomingFrom(hitPred), loop.Counter)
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

  private static bool TryLoadAndKey(IrCmp comparison, IrPhi counter, out IrValue storage,
      out IrType element, out int count, out IrGep gep, out IrLoad load, out IrValue key,
      out HashSet<IrInstruction> addressWork) {
    storage = null!;
    element = null!;
    count = 0;
    gep = null!;
    load = null!;
    key = null!;
    addressWork = new(ReferenceEqualityComparer.Instance);
    var (candidateLoad, candidateKey) = comparison.Lhs is IrLoad
      ? (comparison.Lhs, comparison.Rhs) : (comparison.Rhs, comparison.Lhs);
    if (candidateLoad is not IrLoad read || read.Pointer is not IrGep indexed)
      return false;
    switch (indexed.BasePtr) {
      case IrGlobalVariable global:
        (element, count) = (global.ValueType, global.Count);
        break;
      case IrAlloca alloca when ReferenceEquals(alloca.Parent, counter.Parent?.Parent?.Entry):
        (element, count) = (alloca.Allocated, alloca.Count);
        break;
      default:
        return false;
    }
    if (!read.Type.SameStorage(element) || !candidateKey.Type.SameStorage(element)
        || !StaticArrayIndex.Matches(indexed, counter, element, 0, addressWork))
      return false;

    storage = indexed.BasePtr;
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

  private static void Rewrite(IrFunction function, CountedLoop loop, Search search) {
    var failure = Failure(function, search.Result);
    if (StrictlySorted(search.Keys) && search.Keys.Length >= _MIN_BINARY_KEYS) {
      var root = BuildBinary(function, failure, search, 0, search.Keys.Length - 1);
      ((IrBr)loop.Preheader.Terminator!).Target = root;
    } else {
      var dispatchKey = DispatchKey(loop.Preheader, search);
      var dispatch = new IrSwitch(dispatchKey, failure);
      var seen = new HashSet<long>();
      for (var i = 0; i < search.Keys.Length; ++i)
        if (seen.Add(search.Keys[i]))
          dispatch.AddCase(search.Keys[i], Hit(function, search.Result, i));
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
    node.Append(new IrCondBr(equal, Hit(function, search.Result, mid), order));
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

  private static long Signed(long pattern, int bits) {
    var sign = 1L << (bits - 1);
    return (pattern ^ sign) - sign;
  }
}
