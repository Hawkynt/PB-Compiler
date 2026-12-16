using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Tests.Exec;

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
  public void NativeTree_GivenSignedKeys_ThenEmittedCodeAgreesWithLinearSearch() {
    short[] keys = [-32768, -1000, -10, -1, 0, 10, 1000, 32767];
    var data = keys.SelectMany(key => new byte[] { unchecked((byte)key), unchecked((byte)(key >> 8)) }).ToArray();
    var module = new IrModule("native-search");
    var fn = BuildSearch(module, "search", IrType.I16, IrType.I16, data);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(IrMachinePipeline.TryLowerFunction(fn, new SelectionTarget(Optimize: true),
      out var machine, out var error), Is.True, error);
    Assert.That(X86CallAbi.TryDefinitionStackLayout(fn, out var layout, out error), Is.True, error);

    var asm = new Assembler();
    var search = asm.DefineLabel("search");
    var fail = asm.DefineLabel("fail");
    asm.Mov(Reg.SP, (Imm)0x4000);
    foreach (var key in keys.SelectMany(key => new[] { (int)key - 1, key, key + 1 })
        .Where(key => key is >= short.MinValue and <= short.MaxValue).Distinct()) {
      var expected = Array.IndexOf(keys, (short)key);
      asm.Mov(Reg.AX, (Imm)key);
      asm.Push(Reg.AX);
      asm.Call(search);
      asm.Cmp(Reg.AX, (Imm)expected);
      asm.J(Condition.NotEqual, fail);
      asm.Cmp(Reg.SP, (Imm)0x4000);
      asm.J(Condition.NotEqual, fail);
    }
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);
    asm.MarkLabel(search);
    MachineEmitter.EmitFunction(asm, machine!.Function, machine.Allocation,
      layout.ParameterOffsets, layout.ParameterBytes, allowFrameElision: true);

    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.Zero,
      "all hits and neighboring misses must agree with the linear oracle, without leaking stack space");
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed, 0)]
  [TestCase(CpuTier.P6, CostObjective.Speed, 1)]
  [TestCase(CpuTier.P6, CostObjective.Size, 0)]
  public void StaticSearch_GivenSmallDenseTable_ThenTargetCostSelectsLinearOrDispatch(
      CpuTier tier, CostObjective objective, int expectedChanges) {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "dense", [1, 2, 3, 4, 5, 6]);

    Assert.That(StaticSearchRecognition.Run(module, new TargetCost(tier, objective)), Is.EqualTo(expectedChanges));
    Assert.Multiple(() => {
      Assert.That(HasCycle(fn), Is.EqualTo(expectedChanges == 0));
      Assert.That(fn.AllInstructions.OfType<IrSwitch>().Count(), Is.EqualTo(expectedChanges));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void StaticSearch_GivenSparseWordKeys_ThenDispatchRequiresAFeasibleHash(bool hashable) {
    var module = new IrModule("test");
    var keys = Enumerable.Range(0, 8).SelectMany(i => new byte[] { (byte)(hashable ? i : 0), (byte)i }).ToArray();
    var fn = BuildSearch(module, "sparse", IrType.U16, IrType.U16, keys);

    Assert.That(StaticSearchRecognition.Run(module, new TargetCost(CpuTier.P6, CostObjective.Speed)), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.OfType<IrSwitch>().Any(), Is.EqualTo(hashable));
      Assert.That(fn.Blocks.Any(block => block.Label.StartsWith("bsearch.", StringComparison.Ordinal)),
        Is.EqualTo(!hashable));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void StaticSearch_GivenScaledByteAddressedWordTable_ThenTheOriginalIndexIsReturned(bool widenIndex) {
    var module = new IrModule("test");
    var keys = Enumerable.Range(0, 8).SelectMany(i => new byte[] { (byte)i, (byte)i }).ToArray();
    var fn = BuildSearch(module, "scaled", IrType.U16, IrType.U16, keys,
      byteAddressed: true, widenIndex: widenIndex);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(HasCycle(fn), Is.False);
      for (var key = 0; key < 2048; ++key)
        Assert.That(EvaluateTree(fn, key), Is.EqualTo(key % 257 == 0 ? key / 257 : -1));
    });
  }

  [Test]
  public void StaticSearch_GivenAStoreThroughAnotherGlobalUse_ThenTheLoopRemains() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "mutable", [1, 3, 5, 7, 9, 11, 13, 15]);
    var writer = module.AddFunction(new IrFunction("write", IrType.Void, []));
    var block = writer.CreateBlock("entry");
    var address = block.Append(new IrGep(module.Globals.Single(), new IrConstantInt(IrType.I16, 0)));
    block.Append(new IrStore(new IrConstantInt(IrType.U8, 42), address));
    block.Append(new IrRet());

    Assert.That(StaticSearchRecognition.Run(module), Is.Zero);
    Assert.That(HasCycle(fn), Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(1, 2, 18, false)]
  [TestCase(17, -2, 0, false)]
  [TestCase(2, 1, 17, true)]
  public void SortedConstantSearch_GivenAnInBoundsProgression_ThenEveryKeyReturnsItsOriginalIndex(
      int start, int step, int limit, bool byteAddressed) {
    var module = new IrModule("test");
    var keys = Enumerable.Range(0, 20).Select(i => (byte)(2 * i + 1)).ToArray();
    var fn = BuildSearch(module, "progression", IrType.U8, IrType.U8, keys,
      start: start, step: step, limit: limit, byteAddressed: byteAddressed);
    var visited = new List<int>();
    for (var i = start; step > 0 ? i < limit : i > limit; i += step)
      visited.Add(i);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(HasCycle(fn), Is.False);
      Assert.That(fn.AllInstructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      for (var key = 0; key <= byte.MaxValue; ++key) {
        var expected = visited.FindIndex(i => keys[i] == key);
        Assert.That(EvaluateTree(fn, key), Is.EqualTo(expected < 0 ? -1 : visited[expected]),
          $"key {key}");
      }
    });
  }

  [TestCase(1, 2, 18)]
  [TestCase(18, -2, 0)]
  public void SortedConstantSearch_GivenNonnegativeUnsignedInduction_ThenOriginalIndicesArePreserved(
      int start, int step, int limit) {
    var module = new IrModule("test");
    var keys = Enumerable.Range(0, 20).Select(i => (byte)(2 * i + 1)).ToArray();
    var fn = BuildSearch(module, "unsigned", IrType.U8, IrType.U8, keys,
      start: start, step: step, limit: limit, unsignedCondition: true);
    var visited = new List<int>();
    for (var i = start; step > 0 ? i < limit : i > limit; i += step)
      visited.Add(i);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(HasCycle(fn), Is.False);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      for (var key = 0; key <= byte.MaxValue; ++key) {
        var index = visited.FindIndex(i => keys[i] == key);
        Assert.That(EvaluateTree(fn, key), Is.EqualTo(index < 0 ? -1 : visited[index]));
      }
    });
  }

  [TestCase(-1, 1, 18)]
  [TestCase(17, -2, 0)]
  [TestCase(1, 2, -1)]
  public void SortedConstantSearch_GivenUnsignedInductionCrossingSignedRange_ThenLoopRemains(
      int start, int step, int limit) {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "unsigned-range", IrType.U8, IrType.U8,
      Enumerable.Range(0, 20).Select(i => (byte)i).ToArray(),
      start: start, step: step, limit: limit, unsignedCondition: true);

    Assert.That(StaticSearchRecognition.Run(module), Is.Zero);
    Assert.That(HasCycle(fn), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(-1, 1, 10)]
  [TestCase(1, 2, 20)]
  public void SortedConstantSearch_GivenAnOutOfBoundsProgression_ThenTheLoopRemains(
      int start, int step, int limit) {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "out-of-bounds", IrType.U8, IrType.U8,
      [1, 3, 5, 7, 9, 11, 13, 15, 17, 19], start: start, step: step, limit: limit);

    Assert.That(StaticSearchRecognition.Run(module), Is.Zero);
    Assert.That(HasCycle(fn), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static long EvaluateTree(IrFunction fn, int key) {
    var block = fn.Blocks[0];
    for (var i = 0; i < fn.Blocks.Count; ++i) {
      switch (block.Terminator) {
        case IrRet { Value: IrConstantInt value }:
          return value.Value;
        case IrBr branch:
          block = branch.Target;
          break;
        case IrCondBr { Condition: IrCmp { Rhs: IrConstantInt constant } cmp } branch:
          var takeTrue = cmp.Pred switch {
            IrCmpPred.Eq => key == constant.Value,
            IrCmpPred.Ult => key < constant.Value,
            _ => throw new InvalidOperationException("Unexpected tree predicate"),
          };
          block = takeTrue ? branch.IfTrue : branch.IfFalse;
          break;
        default:
          throw new InvalidOperationException("Unexpected search tree terminator");
      }
    }
    throw new InvalidOperationException("Search tree did not terminate");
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

  [Test]
  public void SortedConstantSearch_GivenRepeatedKey_ThenDecisionTreeReturnsTheEarliestIndex() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "sorted-duplicates", [1, 3, 3, 5, 7, 9, 11, 13, 15]);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var hits = fn.Blocks
      .Where(block => block.Label.StartsWith("bsearch.", StringComparison.Ordinal)
        && !block.Label.StartsWith("bsearch.order.", StringComparison.Ordinal))
      .Select(block => (IrCondBr)block.Terminator!)
      .ToDictionary(
        branch => ((IrConstantInt)((IrCmp)branch.Condition).Rhs).Value,
        branch => ((IrConstantInt)((IrRet)branch.IfTrue.Terminator!).Value!).Value);
    Assert.Multiple(() => {
      Assert.That(hits, Has.Count.EqualTo(8), "a later copy of a key is unreachable and gets no node");
      Assert.That(hits[3], Is.EqualTo(1));
      Assert.That(hits[5], Is.EqualTo(3));
      Assert.That(hits[15], Is.EqualTo(8));
      Assert.That(HasCycle(fn), Is.False);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void RuntimeSearch_GivenMutableWordStorageFromIndexOne_ThenTheLoopRemains() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "mutable-offset", IrType.I16, IrType.I16, new byte[16], start: 1,
      mutableStorage: true);

    Assert.That(StaticSearchRecognition.Run(module), Is.Zero, "ARRAY SCAN covers the complete array only");
    Assert.That(HasCycle(fn), Is.True);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void RuntimeSearch_GivenMutableWordStorage_ThenArrayScanPreservesHitAndFailure(bool unsigned) {
    var module = new IrModule("test");
    var type = unsigned ? IrType.U16 : IrType.I16;
    var fn = BuildSearch(module, "mutable", type, type, new byte[16], mutableStorage: true);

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
      bool invertedEquality = false, int start = 0, int step = 1, int? limit = null, bool byteAddressed = false,
      bool widenIndex = false, bool unsignedCondition = false, bool mutableStorage = false) {
    var count = keys.Length / (tableType.Bits / 8);
    var table = module.AddGlobal(new IrGlobalVariable($"{name}.keys", tableType) {
      Bytes = mutableStorage ? null : keys,
      Count = count,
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
    var predicate = unsignedCondition
      ? step < 0 ? IrCmpPred.Ugt : IrCmpPred.Ult
      : step < 0 ? IrCmpPred.Sgt : IrCmpPred.Slt;
    var inRange = header.Append(new IrCmp(predicate, counter,
      new IrConstantInt(IrType.I16, limit ?? count)));
    header.Append(new IrCondBr(inRange, body, exit));
    IrValue index = counter;
    if (widenIndex)
      index = body.Append(new IrCast(IrCastOp.ZExt, counter, IrType.I32));
    if (byteAddressed && tableType.Bits == 16)
      index = body.Append(new IrBinary(IrBinaryOp.Shl, index, new IrConstantInt(index.Type, 1)));
    var at = body.Append(byteAddressed ? new IrGep(table, index) : new IrGep(table, index, tableType));
    var current = body.Append(new IrLoad(tableType, at));
    var comparison = body.Append(new IrCmp(invertedEquality ? IrCmpPred.Ne : IrCmpPred.Eq, current, key));
    body.Append(invertedEquality ? new IrCondBr(comparison, latch, found) : new IrCondBr(comparison, found, latch));
    found.Append(new IrRet(counter));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, step)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, start), pre);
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
