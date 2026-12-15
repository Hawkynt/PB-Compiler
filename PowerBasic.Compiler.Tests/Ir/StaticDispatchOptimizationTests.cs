using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0334/O0335/O0336 — constant-set search and byte-classification dispatch recovery.</summary>
[TestFixture]
public sealed class StaticDispatchOptimizationTests {

  [Test]
  public void SortedConstantSearch_GivenEightUniqueKeys_ThenItBecomesABalancedDecisionTree() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "sorted", [1, 3, 5, 7, 9, 11, 13, 15]);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(fn.Blocks.Any(block => block.Label.StartsWith("bsearch.", StringComparison.Ordinal)), Is.True);
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(HasCycle(fn), Is.False, "the search loop should have become an acyclic decision tree");
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void SortedConstantSearch_GivenASignedTableAndUnsignedCompatibleKey_ThenOrderingStaysSigned() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "signed", IrType.I8, IrType.U8, [0x80, 0xff, 0, 1, 2, 3, 4, 5]);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var ordering = fn.Blocks
      .Where(block => block.Label.StartsWith("bsearch.order.", StringComparison.Ordinal))
      .SelectMany(block => block.Instructions.OfType<IrCmp>())
      .ToList();
    Assert.Multiple(() => {
      Assert.That(ordering, Is.Not.Empty);
      Assert.That(ordering, Has.All.Matches<IrCmp>(comparison => comparison.Pred == IrCmpPred.Slt),
        "the table's signed ordering defines the binary-search relation even when the key type is unsigned");
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void SortedConstantSearch_GivenPromotedResultPhi_ThenDecisionTreePreservesStoredResultAndFailure(bool directHit) {
    var module = new IrModule("test");
    var (fn, result) = BuildPhiSearch(module, "stored", [1, 3, 5, 7, 9, 11, 13, 15], -7, directHit);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var incoming = result.Operands.Cast<IrConstantInt>().Select(value => value.Value).ToArray();
    Assert.Multiple(() => {
      Assert.That(incoming, Is.EquivalentTo(new long[] { -7, 0, 1, 2, 3, 4, 5, 6, 7 }));
      Assert.That(result.IncomingBlocks.Any(block => block.Label is "header" or "found"), Is.False,
        "the result phi must no longer name predecessors deleted with the linear loop");
      Assert.That(result.IncomingBlocks.Any(block => block.Label.StartsWith("search.fail.", StringComparison.Ordinal)), Is.True);
      Assert.That(fn.Blocks.Any(block => block.Label.StartsWith("bsearch.", StringComparison.Ordinal)), Is.True);
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(HasCycle(fn), Is.False);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void SortedConstantSearch_GivenInvertedNotEqualContinuation_ThenItIsRecognized() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "inverted", IrType.U8, IrType.U8, [1, 3, 5, 7, 9, 11, 13, 15], invertedEquality: true);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(fn.Blocks.Any(block => block.Label.StartsWith("bsearch.", StringComparison.Ordinal)), Is.True);
      Assert.That(HasCycle(fn), Is.False);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void StaticSearch_GivenLoopVariantSearchKey_ThenUnsafeHoistIsDeclined() {
    var module = new IrModule("test");
    var fn = BuildLoopVariantKeySearch(module, "variant-key", [1, 3, 5, 7, 9, 11, 13, 15]);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(HasCycle(fn), Is.True);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void UnsortedConstantSearch_GivenAUniqueStaticSet_ThenItBecomesVerifiedSwitchDispatch() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "set", [17, 2, 91, 4, 33]);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var dispatch = fn.AllInstructions.OfType<IrSwitch>().Single();
    Assert.Multiple(() => {
      Assert.That(dispatch.Cases.Count, Is.EqualTo(5));
      Assert.That(dispatch.DefaultTarget.Terminator, Is.InstanceOf<IrRet>());
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void StaticSearch_GivenDuplicateKeys_ThenDispatchKeepsFirstMatch() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "duplicates", [1, 4, 4, 7, 9, 12, 20, 30]);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var dispatch = fn.AllInstructions.OfType<IrSwitch>().Single();
    Assert.Multiple(() => {
      Assert.That(dispatch.Cases.Count, Is.EqualTo(7));
      Assert.That(((IrConstantInt)((IrRet)dispatch.TargetFor(4).Terminator!).Value!).Value, Is.EqualTo(1));
      Assert.That(((IrConstantInt)((IrRet)dispatch.TargetFor(7).Terminator!).Value!).Value, Is.EqualTo(3));
      Assert.That(((IrConstantInt)((IrRet)dispatch.TargetFor(99).Terminator!).Value!).Value, Is.EqualTo(-1));
      Assert.That(HasCycle(fn), Is.False);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void RuntimeSearch_GivenMutableWordStorage_ThenArrayScanPreservesHitAndFailure(bool unsigned) {
    var module = new IrModule("test");
    var type = unsigned ? IrType.U16 : IrType.I16;
    var fn = BuildSearch(module, "mutable", type, type, new byte[8], mutableStorage: true);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var calls = fn.AllInstructions.OfType<IrCall>().ToList();
    var scan = calls.Single(call => call.Callee.Name == "rt_array_scan_num");
    Assert.Multiple(() => {
      Assert.That(calls.Select(call => call.Callee.Name), Does.Contain("rt_arr_desc"));
      var match = fn.AllInstructions.OfType<IrStore>()
        .Single(store => store.Pointer is IrGlobalVariable { Name: "rt_num_match" }).Value;
      if (unsigned) {
        Assert.That(match, Is.TypeOf<IrCast>());
        Assert.That(((IrCast)match).Op, Is.EqualTo(IrCastOp.ZExt));
        Assert.That(match.Type, Is.EqualTo(IrType.I32), "clear stale upper match bytes before unsigned FILD");
      } else
        Assert.That(match.Type, Is.EqualTo(IrType.I16));
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrBinary>().Any(binary => binary.Op == IrBinaryOp.Sub
        && ReferenceEquals(binary.Lhs, scan) && binary.Rhs is IrConstantInt { Value: 1 }), Is.True);
      Assert.That(fn.AllInstructions.OfType<IrRet>().Any(ret => ret.Value is IrConstantInt { Value: -1 }), Is.True);
      Assert.That(HasCycle(fn), Is.False);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void ByteClassificationChain_GivenThreeConstantClasses_ThenSwitchFormationRecoversTheFsmDispatch() {
    var c = new IrArgument(IrType.U8, 0, "c");
    var fn = new IrFunction("classify", IrType.I16, [c]);
    var head = fn.AddBlock(new IrBasicBlock("head"));
    var second = fn.AddBlock(new IrBasicBlock("second"));
    var third = fn.AddBlock(new IrBasicBlock("third"));
    var digit = fn.AddBlock(new IrBasicBlock("digit"));
    var space = fn.AddBlock(new IrBasicBlock("space"));
    var comma = fn.AddBlock(new IrBasicBlock("comma"));
    var other = fn.AddBlock(new IrBasicBlock("other"));

    var isDigit = head.Append(new IrCmp(IrCmpPred.Eq, c, new IrConstantInt(IrType.U8, (byte)'0')));
    head.Append(new IrCondBr(isDigit, digit, second));
    var isSpace = second.Append(new IrCmp(IrCmpPred.Eq, c, new IrConstantInt(IrType.U8, (byte)' ')));
    second.Append(new IrCondBr(isSpace, space, third));
    var isComma = third.Append(new IrCmp(IrCmpPred.Eq, c, new IrConstantInt(IrType.U8, (byte)',')));
    third.Append(new IrCondBr(isComma, comma, other));
    digit.Append(new IrRet(new IrConstantInt(IrType.I16, 1)));
    space.Append(new IrRet(new IrConstantInt(IrType.I16, 2)));
    comma.Append(new IrRet(new IrConstantInt(IrType.I16, 3)));
    other.Append(new IrRet(new IrConstantInt(IrType.I16, 0)));

    Assert.That(SwitchFormation.Run(fn), Is.EqualTo(1));
    Assert.That(head.Terminator, Is.InstanceOf<IrSwitch>());
    Assert.That(((IrSwitch)head.Terminator!).Cases.Count, Is.EqualTo(3));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static IrFunction BuildSearch(IrModule module, string name, byte[] keys)
    => BuildSearch(module, name, IrType.U8, IrType.U8, keys);

  private static IrFunction BuildSearch(IrModule module, string name, IrType tableType, IrType keyType, byte[] keys,
      bool invertedEquality = false, bool mutableStorage = false) {
    var table = module.AddGlobal(new IrGlobalVariable($"{name}.keys", tableType) {
      Bytes = mutableStorage ? null : keys,
      Count = keys.Length,
      IsZeroInitialized = mutableStorage,
    });
    var key = new IrArgument(keyType, 0, "key");
    var fn = module.AddFunction(new IrFunction(name, IrType.I16, [key]));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var found = fn.AddBlock(new IrBasicBlock("found"));
    var latch = fn.AddBlock(new IrBasicBlock("latch"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));

    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var inRange = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, keys.Length)));
    header.Append(new IrCondBr(inRange, body, exit));
    var at = body.Append(new IrGep(table, counter, tableType));
    var current = body.Append(new IrLoad(tableType, at));
    var comparison = body.Append(new IrCmp(invertedEquality ? IrCmpPred.Ne : IrCmpPred.Eq, current, key));
    body.Append(invertedEquality ? new IrCondBr(comparison, latch, found) : new IrCondBr(comparison, found, latch));
    found.Append(new IrRet(counter));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), pre);
    counter.AddIncoming(next, latch);
    exit.Append(new IrRet(new IrConstantInt(IrType.I16, -1)));
    return fn;
  }

  private static (IrFunction Function, IrPhi Result) BuildPhiSearch(IrModule module, string name, byte[] keys,
      long failure, bool directHit) {
    var table = module.AddGlobal(new IrGlobalVariable($"{name}.keys", IrType.U8) {
      Bytes = keys,
      Count = keys.Length,
      IsZeroInitialized = false,
    });
    var key = new IrArgument(IrType.U8, 0, "key");
    var fn = module.AddFunction(new IrFunction(name, IrType.I16, [key]));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var found = directHit ? body : fn.AddBlock(new IrBasicBlock("found"));
    var latch = fn.AddBlock(new IrBasicBlock("latch"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));

    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var inRange = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, keys.Length)));
    header.Append(new IrCondBr(inRange, body, exit));
    var at = body.Append(new IrGep(table, counter, IrType.U8));
    var current = body.Append(new IrLoad(IrType.U8, at));
    var equal = body.Append(new IrCmp(IrCmpPred.Eq, current, key));
    body.Append(new IrCondBr(equal, directHit ? exit : found, latch));
    if (!directHit)
      found.Append(new IrBr(exit));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), pre);
    counter.AddIncoming(next, latch);
    var result = exit.AppendPhi(new IrPhi(IrType.I16));
    result.AddIncoming(new IrConstantInt(IrType.I16, failure), header);
    result.AddIncoming(counter, found);
    exit.Append(new IrRet(result));
    return (fn, result);
  }

  private static IrFunction BuildLoopVariantKeySearch(IrModule module, string name, byte[] keys) {
    var table = module.AddGlobal(new IrGlobalVariable($"{name}.keys", IrType.U8) {
      Bytes = keys,
      Count = keys.Length,
      IsZeroInitialized = false,
    });
    var fn = module.AddFunction(new IrFunction(name, IrType.U8, []));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var found = fn.AddBlock(new IrBasicBlock("found"));
    var latch = fn.AddBlock(new IrBasicBlock("latch"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));

    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.U8));
    var inRange = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.U8, keys.Length)));
    header.Append(new IrCondBr(inRange, body, exit));
    var at = body.Append(new IrGep(table, counter, IrType.U8));
    var current = body.Append(new IrLoad(IrType.U8, at));
    var equal = body.Append(new IrCmp(IrCmpPred.Eq, current, counter));
    body.Append(new IrCondBr(equal, found, latch));
    found.Append(new IrRet(counter));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.U8, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.U8, 0), pre);
    counter.AddIncoming(next, latch);
    exit.Append(new IrRet(new IrConstantInt(IrType.U8, 0xff)));
    return fn;
  }

  private static bool HasCycle(IrFunction fn) {
    var visited = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    var active = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    foreach (var block in fn.Blocks)
      if (Visit(block))
        return true;
    return false;

    bool Visit(IrBasicBlock block) {
      if (visited.Contains(block))
        return false;
      if (!active.Add(block))
        return true;
      foreach (var successor in block.Successors)
        if (Visit(successor))
          return true;
      active.Remove(block);
      visited.Add(block);
      return false;
    }
  }
}
