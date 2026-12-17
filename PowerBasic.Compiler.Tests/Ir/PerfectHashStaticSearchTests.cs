using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0335 — byte static searches must reach the word-sized backend dispatch selector.</summary>
[TestFixture]
public sealed class PerfectHashStaticSearchTests {

  /// <summary>
  /// Deliberately UNORDERED. A strictly ascending table of this many keys is lowered as a binary
  /// search instead, which needs no switch subject at all; the dispatch these tests are about is the
  /// one an unordered table still requires.
  /// </summary>
  private static readonly byte[] _hashKeys = [50, 16, 135, 67, 33, 118, 84, 101];

  [Test]
  public void StaticSearch_GivenUnsignedByteKeys_ThenSwitchSubjectIsZeroExtendedToWord() {
    var module = new IrModule("test");
    var fn = BuildSearch(module, "unsigned", IrType.U8, IrType.I8, _hashKeys);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var dispatch = fn.AllInstructions.OfType<IrSwitch>().Single();
    var extension = dispatch.Condition as IrCast;

    Assert.Multiple(() => {
      Assert.That(extension, Is.Not.Null);
      Assert.That(extension!.Op, Is.EqualTo(IrCastOp.ZExt));
      Assert.That(extension.Type, Is.EqualTo(IrType.U16));
      Assert.That(extension.Value.Type, Is.EqualTo(IrType.I8),
        "the table's unsigned interpretation, not the key's declared signedness, defines the extension");
      Assert.That(dispatch.Cases.Select(@case => @case.Value), Is.EqualTo(_hashKeys.Select(value => (long)value)));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void StaticSearch_GivenSignedByteKeys_ThenSwitchSubjectIsSignExtendedToWord() {
    byte[] keys = [18, 0x80, 103, 35, 1, 86, 52, 69];
    var module = new IrModule("test");
    var fn = BuildSearch(module, "signed", IrType.I8, IrType.U8, keys);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var dispatch = fn.AllInstructions.OfType<IrSwitch>().Single();
    var extension = dispatch.Condition as IrCast;

    Assert.Multiple(() => {
      Assert.That(extension, Is.Not.Null);
      Assert.That(extension!.Op, Is.EqualTo(IrCastOp.SExt));
      Assert.That(extension.Type, Is.EqualTo(IrType.I16));
      Assert.That(extension.Value.Type, Is.EqualTo(IrType.U8),
        "equality searched raw byte patterns, so the table determines how those patterns become word keys");
      Assert.That(dispatch.Cases.Select(@case => @case.Value), Does.Contain(-128));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void StaticSearch_GivenHigherBitWindow_ThenDataHashVerifiesEveryBytePattern() {
    byte[] keys = [0x50, 0x10, 0x70, 0x30, 0x20, 0x60, 0x40, 0x00];
    var module = new IrModule("test");
    var fn = BuildSearch(module, "window", IrType.U8, IrType.U8, keys);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var table = module.Globals.Single(global => global.Name.StartsWith(".datahash.", StringComparison.Ordinal));
    var pre = fn.Blocks.Single(block => block.Label == "pre");
    var shift = pre.Instructions.OfType<IrBinary>().Single(binary => binary.Op == IrBinaryOp.LShr);
    var mask = pre.Instructions.OfType<IrBinary>().Single(binary => binary.Op == IrBinaryOp.And);
    var shiftCount = (int)((IrConstantInt)shift.Rhs).Value;
    var maskValue = (int)((IrConstantInt)mask.Rhs).Value;
    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.OfType<IrSwitch>(), Is.Empty);
      Assert.That(table.Bytes, Has.Length.EqualTo(8));
      Assert.That(pre.Instructions.OfType<IrLoad>().Count(), Is.EqualTo(2));
      Assert.That(((IrCondBr)pre.Terminator!).Condition, Is.TypeOf<IrCmp>());
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });

    for (var input = 0; input < 256; ++input) {
      var index = table.Bytes![(input >> shiftCount) & maskValue];
      var actual = keys[index] == input ? index : -1;
      Assert.That(actual, Is.EqualTo(Array.IndexOf(keys, (byte)input)), $"key {input}");
    }
  }

  [Test]
  public void StaticSearch_GivenNoCompactWindow_ThenExistingSwitchIsRetained() {
    byte[] keys = [0x80, 0x01, 0x40, 0x02, 0x20, 0x04, 0x10, 0x08];
    var module = new IrModule("test");
    var fn = BuildSearch(module, "sparse", IrType.U8, IrType.U8, keys);

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.OfType<IrSwitch>().Count(), Is.EqualTo(1));
      Assert.That(module.Globals.Count, Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void StaticSearch_GivenParallelRecordPayload_ThenOnlyReadAfterVerification(bool mutable) {
    byte[] keys = [0x50, 0x10, 0x70, 0x30, 0x20, 0x60, 0x40, 0x00];
    var module = new IrModule("test");
    var fn = BuildSearch(module, "record", IrType.U8, IrType.U8, keys);
    var payload = module.AddGlobal(new IrGlobalVariable("records.values", IrType.I16) {
      Bytes = [10, 0, 20, 0, 30, 0, 40, 0, 50, 0, 60, 0, 70, 0, 80, 0],
      Count = keys.Length,
      IsZeroInitialized = false,
    });
    var found = fn.Blocks.Single(block => block.Label == "found");
    var originalReturn = (IrRet)found.Terminator!;
    var address = found.InsertBefore(new IrGep(payload, originalReturn.Value!, IrType.I16), originalReturn);
    var value = found.InsertBefore(new IrLoad(IrType.I16, address), originalReturn);
    originalReturn.EraseFromParent();
    found.Append(new IrRet(value));

    if (mutable) {
      var pre = fn.Blocks.Single(block => block.Label == "pre");
      var writable = pre.InsertBefore(new IrGep(payload, new IrConstantInt(IrType.I16, 0), IrType.I16),
        pre.Terminator!);
      pre.InsertBefore(new IrStore(new IrConstantInt(IrType.I16, 99), writable), pre.Terminator!);
      Assert.That(StaticSearchRecognition.Run(module), Is.Zero);
      return;
    }

    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var branch = (IrCondBr)fn.Blocks.Single(block => block.Label == "pre").Terminator!;
    var payloadLoad = fn.AllInstructions.OfType<IrLoad>()
      .Single(load => load.Pointer is IrGep gep && ReferenceEquals(gep.BasePtr, payload));
    Assert.Multiple(() => {
      Assert.That(payloadLoad.Parent, Is.SameAs(branch.IfTrue));
      Assert.That(((IrRet)branch.IfTrue.Terminator!).Value, Is.SameAs(payloadLoad));
      Assert.That(((IrConstantInt)((IrRet)branch.IfFalse.Terminator!).Value!).Value, Is.EqualTo(-1));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void StaticSearch_GivenForwardingBlock_ThenOnlyUnconditionalPathIsRewritten(bool bypass) {
    byte[] keys = [0x50, 0x10, 0x70, 0x30, 0x20, 0x60, 0x40, 0x00];
    var module = new IrModule("test");
    var fn = BuildSearch(module, "forward", IrType.U8, IrType.U8, keys);
    var body = fn.Blocks.Single(block => block.Label == "body");
    var branch = (IrCondBr)body.Terminator!;
    var latch = branch.IfFalse;
    var forwarding = fn.CreateBlock("forwarding");
    branch.IfFalse = forwarding;
    if (bypass) {
      // A conditional early exit cannot be deleted just because its predicate
      // is defined outside the loop and hence is not in the instruction whitelist.
      var pre = fn.Blocks.Single(block => block.Label == "pre");
      var test = pre.InsertBefore(new IrCmp(IrCmpPred.Eq, fn.Parameters[0],
        new IrConstantInt(IrType.U8, 42)), pre.Terminator!);
      var other = fn.CreateBlock("other.return");
      other.Append(new IrRet(new IrConstantInt(IrType.I16, -99)));
      forwarding.Append(new IrCondBr(test, other, latch));
    } else
      forwarding.Append(new IrBr(latch));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(bypass ? 0 : 1));
    Assert.Multiple(() => {
      Assert.That(fn.Blocks.Contains(forwarding), Is.EqualTo(bypass));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void StaticSearch_GivenStridedRecordLookup_ThenTheOriginalHitReceivesOnlyVerifiedIndices() {
    byte[] keys = [0x50, 0x10, 0x70, 0x30, 0x20, 0x60, 0x40, 0x00];
    var module = new IrModule("test");
    var fn = BuildSearch(module, "records", IrType.U8, IrType.U8, keys);
    var records = module.AddGlobal(new IrGlobalVariable("records", IrType.U8) {
      Count = keys.Length * 4,
      Bytes = new byte[keys.Length * 4],
      IsZeroInitialized = false,
    });
    var found = fn.Blocks.Single(block => block.Label == "found");
    var ret = (IrRet)found.Terminator!;
    var stride = found.InsertBefore(new IrBinary(IrBinaryOp.Mul, ret.Value!,
      new IrConstantInt(IrType.I16, 4)), ret);
    var offset = found.InsertBefore(new IrBinary(IrBinaryOp.Add, stride,
      new IrConstantInt(IrType.I16, 2)), ret);
    var field = found.InsertBefore(new IrGep(records, offset), ret);
    var value = found.InsertBefore(new IrLoad(IrType.I16, field), ret);
    ret.EraseFromParent();
    found.Append(new IrRet(value));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var phi = found.Phis.Single();
    var pre = fn.Blocks.Single(block => block.Label == "pre");
    var verification = (IrCondBr)pre.Terminator!;
    Assert.Multiple(() => {
      Assert.That(fn.Blocks.Contains(found), Is.True);
      Assert.That(stride.Lhs, Is.SameAs(phi));
      Assert.That(phi.IncomingBlocks.Single(), Is.SameAs(verification.IfTrue));
      Assert.That(((IrBr)verification.IfTrue.Terminator!).Target, Is.SameAs(found));
      Assert.That(((IrRet)found.Terminator!).Value, Is.SameAs(value));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void StaticSearch_GivenMultiBlockRecordLookup_ThenPreservesContinuationAndFailurePhi() {
    byte[] keys = [0x50, 0x10, 0x70, 0x30, 0x20, 0x60, 0x40, 0x00];
    var module = new IrModule("test");
    var fn = BuildSearch(module, "region", IrType.U8, IrType.U8, keys);
    var records = module.AddGlobal(new IrGlobalVariable("records", IrType.U8) {
      Count = keys.Length * 4,
      Bytes = new byte[keys.Length * 4],
      IsZeroInitialized = false,
    });
    var found = fn.Blocks.Single(block => block.Label == "found");
    var header = fn.Blocks.Single(block => block.Label == "header");
    var exit = fn.Blocks.Single(block => block.Label == "exit");
    var ret = (IrRet)found.Terminator!;
    var stride = found.InsertBefore(new IrBinary(IrBinaryOp.Mul, ret.Value!,
      new IrConstantInt(IrType.I16, 4)), ret);
    var read = fn.CreateBlock("record.read");
    var field = read.Append(new IrGep(records, stride));
    var value = read.Append(new IrLoad(IrType.I16, field));
    read.Append(new IrBr(exit));
    ret.EraseFromParent();
    found.Append(new IrBr(read));
    var failure = ((IrRet)exit.Terminator!).Value!;
    exit.Terminator!.EraseFromParent();
    var result = exit.AppendPhi(new IrPhi(IrType.I16));
    result.AddIncoming(failure, header);
    result.AddIncoming(value, read);
    exit.Append(new IrRet(result));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(1));
    var index = found.Phis.Single();
    var pre = fn.Blocks.Single(block => block.Label == "pre");
    var verification = (IrCondBr)pre.Terminator!;
    Assert.Multiple(() => {
      Assert.That(fn.Blocks.Contains(read), Is.True);
      Assert.That(stride.Lhs, Is.SameAs(index));
      Assert.That(index.IncomingBlocks.Single(), Is.SameAs(verification.IfTrue));
      Assert.That(result.IncomingFrom(read), Is.SameAs(value));
      Assert.That(result.IncomingFrom(verification.IfFalse), Is.SameAs(failure));
      Assert.That(result.IncomingFrom(header), Is.Null);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  private static IrFunction BuildSearch(IrModule module, string name, IrType tableType, IrType keyType, byte[] keys) {
    var table = module.AddGlobal(new IrGlobalVariable($"{name}.keys", tableType) {
      Bytes = keys,
      Count = keys.Length,
      IsZeroInitialized = false,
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
    var equal = body.Append(new IrCmp(IrCmpPred.Eq, current, key));
    body.Append(new IrCondBr(equal, found, latch));
    found.Append(new IrRet(counter));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), pre);
    counter.AddIncoming(next, latch);
    exit.Append(new IrRet(new IrConstantInt(IrType.I16, -1)));
    return fn;
  }
}
