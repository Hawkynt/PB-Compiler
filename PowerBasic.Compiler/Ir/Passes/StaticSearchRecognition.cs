using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir.Analysis;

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
  private sealed record RecordComparison(IrGlobalVariable Table, IrFunction Callee, IrConstantInt Size,
    IrType OffsetType, IrCallConvention Convention);
  private sealed record StringViewComparison(IrCall Table, IrFunction Callee, IrConstantInt Size,
    IrValue[] KeyView, IrCallConvention Convention);
  private sealed record Search(IrValue Key, long[] Keys, int[] Indices, bool Unsigned, SearchResult Result,
    RecordComparison? Record = null, StringViewComparison? View = null) {
    public bool IsCompound => this.Record is not null || this.View is not null;
  }

  /// <summary>Rewrites recognized searches; returns the number replaced.</summary>
  public static int Run(IrModule module) => Run(module, null);

  /// <summary>Recognizes searches using the native target's profitability policy when supplied.</summary>
  public static int Run(IrModule module, TargetCost? cost) {
    ArgumentNullException.ThrowIfNull(module);
    // Inline assembly can name globals without an explicit pointer use.
    if (module.Functions.Any(function => function.HasInlineAsm))
      return 0;
    var rewritten = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToList()) {
      if (function.HasErrorHandler || function.HasInlineAsm)
        continue;
      foreach (var header in function.Blocks.ToList()) {
        if (header.Parent is null || CountedLoop.Match(function, header, allowNonnegativeUnsigned: true) is not { } loop
            || !TryMatch(function, loop, out var search))
          continue;
        var ordered = search.IsCompound || StrictlySorted(search.Keys);
        var form = cost?.ChooseStaticSearch(search.Keys, search.Indices.Length, ordered, search.IsCompound)
          ?? (ordered && search.Indices.Length >= _MIN_BINARY_KEYS ? IrStaticSearchForm.Binary : IrStaticSearchForm.Switch);
        if (form == IrStaticSearchForm.Linear)
          continue;
        if (search.View is { Callee.Name: "rt_str_compare_eq_view" } view) {
          var orderedView = FindOrderedView(module, view.Callee);
          if (orderedView is null)
            continue;
          search = search with { View = view with { Callee = orderedView } };
        }
        Rewrite(function, loop, search, form);
        ++rewritten;
      }
    }
    return rewritten;
  }

  private static IrFunction? FindOrderedView(IrModule module, IrFunction equality) {
    const string name = "rt_str_compare_view";
    if (module.FindFunction(name) is { } existing)
      return existing.IsDeclaration && existing.ReturnType.Equals(equality.ReturnType)
        && existing.Parameters.Select(parameter => parameter.Type)
          .SequenceEqual(equality.Parameters.Select(parameter => parameter.Type))
        ? existing : null;
    return module.AddFunction(new IrFunction(name, equality.ReturnType,
      equality.Parameters.Select((parameter, index) => new IrArgument(parameter.Type, index)).ToArray()));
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

      if (!TryScalarSearch(loop, start, step, comparison, result, out var candidate, out var operands)
          && !TryRecordSearch(loop, start, step, comparison, result, out candidate, out operands)
          && !TryStringSearch(loop, start, step, comparison, result, out candidate, out operands))
        continue;
      if (candidate.Key is IrInstruction { Parent: { } keyBlock } && loop.Region.Contains(keyBlock))
        continue;
      var allowed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) {
        loop.Counter, loop.Test, next, comparison, branch, found.Terminator!,
      };
      allowed.UnionWith(operands);
      foreach (var regionBlock in loop.Region)
        if (regionBlock.Terminator is { } terminator)
          allowed.Add(terminator);
      if (loop.Region.SelectMany(regionBlock => regionBlock.Instructions).Any(instruction => !allowed.Contains(instruction)))
        continue;
      if (loop.Region.SelectMany(regionBlock => regionBlock.Instructions).Any(instruction =>
          instruction.Users.Any(user => user.Parent is not null && !loop.Region.Contains(user.Parent)
            && !(ReferenceEquals(instruction, loop.Counter) && ReferenceEquals(user, result.Phi)))))
        continue;

      search = candidate;
      return true;
    }
    return false;
  }

  private static bool TryScalarSearch(CountedLoop loop, IrConstantInt start, IrConstantInt step,
      IrCmp comparison, SearchResult result, out Search search, out IrInstruction[] operands) {
    search = null!;
    operands = [];
    if (!TryLoadAndKey(comparison, out var table, out var gep, out var load, out var key)
        || load.IsDeviceRead || !ReadOnly(table)
        || !TryKeys(table, loop, start, step, out var keys, out var indices)
        || !TryIndexExpression(gep.ByteOffset, loop.Counter, gep.ElementType is null ? table.ValueType.Bits / 8 : 1,
          indices, out var indexOps)
        || keys.Distinct().Count() != keys.Length)
      return false;
    // Reverse a descending traversal into ascending key order without renumbering its hits.
    if (keys.Length >= _MIN_BINARY_KEYS && StrictlyDescending(keys)) {
      Array.Reverse(keys);
      Array.Reverse(indices);
    }
    search = new(key, keys, indices, table.ValueType.IsUnsigned, result);
    operands = [.. indexOps, gep, load];
    return true;
  }

  private static bool TryRecordSearch(CountedLoop loop, IrConstantInt start, IrConstantInt step,
      IrCmp comparison, SearchResult result, out Search search, out IrInstruction[] operands) {
    search = null!;
    operands = [];
    var value = comparison.Lhs is IrConstantInt { IsZero: true } ? comparison.Rhs
      : comparison.Rhs is IrConstantInt { IsZero: true } ? comparison.Lhs : null;
    if (value is not IrCall call || !IsRawCompare(call) || call.Callee is not IrFunction callee
        || call.GetOperand(3) is not IrConstantInt { Type.Bits: 32, Value: > 0 and <= short.MaxValue } size)
      return false;
    var gep = call.GetOperand(1) as IrGep ?? call.GetOperand(2) as IrGep;
    if (gep is not { ElementType: null, BasePtr: IrGlobalVariable table }
        || table.ValueType is not { Kind: IrTypeKind.Int, Bits: 8 } || table.Bytes is not { } bytes
        || bytes.Length != table.Count || bytes.Length % size.Value != 0 || !ReadOnly(table))
      return false;
    var key = ReferenceEquals(gep, call.GetOperand(1)) ? call.GetOperand(2) : call.GetOperand(1);
    var width = (int)size.Value;
    if (!key.Type.IsPointer || ReferenceEquals(key, gep)
        || !TryIndices(loop, start, step, bytes.Length / width, out var indices)
        || indices.Length < _MIN_BINARY_KEYS
        || !TryIndexExpression(gep.ByteOffset, loop.Counter, width, indices, out var indexOps))
      return false;
    if (!TryOrderRecords(bytes, width, indices))
      return false;

    search = new(key, [], indices, false, result, new(table, callee, size, gep.ByteOffset.Type, call.Convention));
    operands = [.. indexOps, gep, call];
    return true;
  }

  private static bool TryStringSearch(CountedLoop loop, IrConstantInt start, IrConstantInt step,
      IrCmp comparison, SearchResult result, out Search search, out IrInstruction[] operands) {
    search = null!;
    operands = [];
    var value = comparison.Lhs is IrConstantInt { IsZero: true } ? comparison.Rhs
      : comparison.Rhs is IrConstantInt { IsZero: true } ? comparison.Lhs : null;
    if (value is not IrCall { ArgCount: 6, Type.Bits: 32,
          Callee: IrFunction { Name: "rt_str_compare_view" or "rt_str_compare_eq_view", IsDeclaration: true } callee } call
        || result.Phi is null)
      return false;

    for (var side = 1; side <= 4; side += 3) {
      if (call.GetOperand(side) is not IrCall literal
          || !TryLiteralBytes(loop, literal, call, out var bytes)
          || call.GetOperand(side + 2) is not IrConstantInt { Type.Bits: 32, Value: > 0 and <= short.MaxValue } size
          || bytes.Length % size.Value != 0
          || call.GetOperand(side + 1) is not IrBinary { Op: IrBinaryOp.Add, Type.Bits: 32 } oneBased
          || oneBased.Rhs is not IrConstantInt { Value: 1 })
        continue;
      var width = (int)size.Value;
      if (!TryIndices(loop, start, step, bytes.Length / width, out var indices)
          || indices.Length < _MIN_BINARY_KEYS
          || !TryIndexExpression(oneBased.Lhs, loop.Counter, width, indices, out var indexOps)
          || !TryOrderRecords(bytes, width, indices))
        continue;

      var other = side == 1 ? 4 : 1;
      IrValue[] keyView = [call.GetOperand(other), call.GetOperand(other + 1), call.GetOperand(other + 2)];
      if (!keyView[0].Type.IsPointer || ReferenceEquals(keyView[0], literal)
          || keyView[1].Type.Bits != 32 || keyView[2].Type.Bits != 32
          || keyView.Any(arg => arg is IrInstruction { Parent: { } block } && loop.Region.Contains(block)))
        continue;

      search = new(keyView[0], [], indices, false, result,
        View: new(literal, callee, size, keyView, call.Convention));
      operands = [.. indexOps, oneBased, call];
      return true;
    }
    return false;
  }

  private static bool TryLiteralBytes(CountedLoop loop, IrCall literal, IrCall compare, out byte[] bytes) {
    bytes = [];
    if (!ReferenceEquals(literal.Parent, loop.Preheader)
        || literal.Callee is not IrFunction { Name: "rt_str_const", IsDeclaration: true }
        || literal.ArgCount != 2 || !literal.Type.IsPointer
        || literal.GetOperand(1) is not IrGlobalVariable { ValueType.Bits: 8, Bytes: { } data } global
        || !global.ValueType.IsInteger || data.Length > short.MaxValue
        || literal.GetOperand(2) is not IrConstantInt { Type.Bits: 32 } length || length.Value != data.Length)
      return false;

    // Literal blobs carry their extent in Bytes and the allocation length, not in the typed Count.
    // The allocation remains in the preheader and exactly one release remains in the common exit.
    // No other reader or writer can change the literal's handle before or during the search.
    var users = literal.Users.Where(user => !ReferenceEquals(user, compare)).ToArray();
    if (users is not [IrCall { ArgCount: 1, Callee: IrFunction { Name: "rt_str_free", IsDeclaration: true } } free]
        || !ReferenceEquals(free.Parent, loop.Exit) || !ReferenceEquals(free.GetOperand(1), literal)
        || !ReadOnlyGlobals.TryCollectReads(global, true,
          (user, address) => ReferenceEquals(user, literal) && ReferenceEquals(address, global), out _))
      return false;
    bytes = data;
    return true;
  }

  private static bool IsRawCompare(IrInstruction instruction)
    => instruction is IrCall { ArgCount: 3, Type.Bits: 32,
      Callee: IrFunction { Name: "rt_mem_compare", IsDeclaration: true } };

  private static bool TryOrderRecords(byte[] bytes, int width, int[] indices) {
    var direction = 0;
    for (var i = 1; i < indices.Length; ++i) {
      var order = bytes.AsSpan(indices[i - 1] * width, width)
        .SequenceCompareTo(bytes.AsSpan(indices[i] * width, width));
      if (order == 0 || direction != 0 && Math.Sign(order) != direction)
        return false;
      direction = Math.Sign(order);
    }
    if (direction > 0)
      Array.Reverse(indices);
    return true;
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

  private static bool TryLoadAndKey(IrCmp comparison, out IrGlobalVariable table,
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
        || indexed.BasePtr is not IrGlobalVariable global
        || indexed.ElementType is { } elementType && !elementType.SameStorage(global.ValueType)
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

  private static bool ReadOnly(IrGlobalVariable table)
    => ReadOnlyGlobals.TryCollectReads(table, true, IsRawCompareRead, out _);

  private static bool IsRawCompareRead(IrInstruction instruction, IrValue address)
    => IsRawCompare(instruction) && instruction is IrCall call
       && (ReferenceEquals(call.GetOperand(1), address) || ReferenceEquals(call.GetOperand(2), address))
       && !ReferenceEquals(call.GetOperand(3), address);

  private static bool TryIndexExpression(IrValue index, IrPhi counter, int scale, int[] indices,
      out IrInstruction[] operations) {
    operations = [];
    var addressOps = new List<IrInstruction>();
    // GEP displacements are interpreted as signed indices. Prove the exact mathematical
    // extent fits even if the IR happens to give the index an unsigned storage type.
    var lastOffset = (long)indices.Max() * scale;
    if (index.Type.Bits is not (8 or 16 or 32 or 64)
        || !ValueRange.OfType(index.Type.WithSign(true)).Contains(lastOffset))
      return false;
    if (scale != 1) {
      if (index is not IrBinary binary || binary.Rhs is not IrConstantInt constant
          || !constant.Type.SameStorage(binary.Lhs.Type))
        return false;
      var matchesScale = binary.Op == IrBinaryOp.Mul && constant.Value == scale
        || binary.Op == IrBinaryOp.Shl && constant.Value is >= 0 and < 31 && (1L << (int)constant.Value) == scale;
      if (!matchesScale)
        return false;
      addressOps.Add(binary);
      index = binary.Lhs;
    }
    if (index is IrCast { Op: IrCastOp.ZExt or IrCastOp.SExt } cast
        && cast.Type.Bits > cast.Value.Type.Bits) {
      addressOps.Add(cast);
      index = cast.Value;
    }
    if (!ReferenceEquals(index, counter))
      return false;
    operations = [.. addressOps];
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
        || !TryIndices(loop, start, step, table.Count, out indices))
      return false;

    keys = new long[indices.Length];
    for (var i = 0; i < keys.Length; ++i) {
      var index = indices[i];
      var pattern = width == 1 ? bytes[index] : bytes[index * 2] | (bytes[index * 2 + 1] << 8);
      keys[i] = table.ValueType.IsUnsigned ? pattern : Signed(pattern, table.ValueType.Bits);
    }
    return true;
  }

  private static bool TryIndices(CountedLoop loop, IrConstantInt start, IrConstantInt step,
      int count, out int[] indices) {
    indices = [];
    if (loop.Trips < _MIN_STATIC_KEYS || loop.Trips > count
        || loop.Test.Rhs is not IrConstantInt limit
        || CountedLoop.Truncate(loop.Counter.Type, limit.Value) != limit.Value)
      return false;
    // CountedLoop supplies the trip count, but its simulation permits wrapping. A static
    // search needs a stronger proof: every accessed index and the final increment are exact.
    var value = start.Value;
    if (CountedLoop.Truncate(loop.Counter.Type, value) != value
        || CountedLoop.Truncate(loop.Counter.Type, step.Value) != step.Value)
      return false;
    indices = new int[(int)loop.Trips];
    for (var i = 0; i < indices.Length; ++i) {
      if (value < 0 || value >= count)
        return false;
      indices[i] = (int)value;
      if (step.Value > 0 && value > long.MaxValue - step.Value)
        return false;
      // The visited value is nonnegative, so a negative long step cannot underflow.
      value += step.Value;
      if (CountedLoop.Truncate(loop.Counter.Type, value) != value)
        return false;
    }
    return true;
  }

  private static void Rewrite(IrFunction function, CountedLoop loop, Search search, IrStaticSearchForm form) {
    var failure = Failure(function, search.Result);
    if (form == IrStaticSearchForm.Binary) {
      var root = BuildBinary(function, failure, search, 0, search.Indices.Length - 1);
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
    IrValue subject = search.Key;
    IrConstantInt constant;
    if (search.View is { } view) {
      var start = new IrConstantInt(IrType.I32, 1 + (long)search.Indices[mid] * view.Size.Value);
      subject = node.Append(new IrCall(IrType.I32, view.Callee,
        [.. view.KeyView, view.Table, start, view.Size], view.Convention));
      constant = new IrConstantInt(IrType.I32, 0);
    } else if (search.Record is { } record) {
      var offset = new IrConstantInt(record.OffsetType, (long)search.Indices[mid] * record.Size.Value);
      var address = node.Append(new IrGep(record.Table, offset));
      subject = node.Append(new IrCall(IrType.I32, record.Callee,
        [search.Key, address, record.Size], record.Convention));
      constant = new IrConstantInt(IrType.I32, 0);
    } else
      constant = new IrConstantInt(search.Key.Type, search.Keys[mid]);
    var equal = node.Append(new IrCmp(IrCmpPred.Eq, subject, constant));
    node.Append(new IrCondBr(equal, Hit(function, search.Result, search.Indices[mid]), order));
    var less = order.Append(new IrCmp(search.Unsigned ? IrCmpPred.Ult : IrCmpPred.Slt, subject, constant));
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

/// <summary>Profitability decision for an already proven static search.</summary>
internal enum IrStaticSearchForm { Linear, Binary, Switch }
