using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0330/O0339 — memory-loop recognition and constant-size specialization.</summary>
[TestFixture]
public sealed class LibraryAndMemoryIdiomTests {

  private static readonly TargetCost _baseline = new(CpuTier.I8086, CostObjective.Balanced);
  private static readonly TargetCost _speed286 = new(CpuTier.I80286, CostObjective.Speed);
  private static readonly TargetCost _speed386 = new(CpuTier.I80386, CostObjective.Speed);
  private static readonly TargetCost _speedP6 = new(CpuTier.P6, CostObjective.Speed);
  private static readonly TargetCost _sizeP6 = new(CpuTier.P6, CostObjective.Size);

  [Test]
  public void FillLoop_GivenAUnitStrideByteStore_ThenItBecomesMemset() {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("fill", IrType.Void));
    BuildFillLoop(fn, new IrConstantInt(IrType.I8, 0x5a), 12);

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(1));
    var call = fn.AllInstructions.OfType<IrCall>().Single();
    Assert.That((call.Callee as IrFunction)?.Name, Is.EqualTo("llvm.memset.p0.i32"));
    Assert.That(call.Args.ElementAt(2), Is.InstanceOf<IrConstantInt>());
    Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(12));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(17001, 17001, 0, false, true)]
  [TestCase(17001, 17001, 0, true, true)]
  [TestCase(17001, 17000, 0, false, false)]
  [TestCase(17001, 17001, 7, false, false)]
  public void WordFill_GivenContiguousKnownStorage_ThenOnlyInBoundsZeroBecomesMemset(
      int trips, int capacity, int value, bool carried, bool expected) {
    var module = new IrModule("wordfill");
    var fn = module.AddFunction(new IrFunction("fill", IrType.Void));
    var pre = fn.CreateBlock("pre");
    var target = pre.Append(new IrAlloca(IrType.I16) { Count = capacity });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, trips);
    IrValue offset;
    if (carried) {
      var byteIndex = header.AppendPhi(new IrPhi(IrType.I32));
      var advance = latch.Append(new IrBinary(IrBinaryOp.Add, byteIndex, new IrConstantInt(IrType.I32, 2)));
      byteIndex.AddIncoming(new IrConstantInt(IrType.I32, 0), pre);
      byteIndex.AddIncoming(advance, latch);
      offset = byteIndex;
    } else {
      var index = body.Append(new IrCast(IrCastOp.SExt, counter, IrType.I32));
      offset = body.Append(new IrBinary(IrBinaryOp.Shl, index, new IrConstantInt(IrType.I32, 1)));
    }
    var address = body.Append(new IrGep(target, offset));
    body.Append(new IrStore(new IrConstantInt(IrType.I16, value), address));
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, trips);

    Assert.That(LibraryCallRecognition.Run(module, 32768), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var call = fn.AllInstructions.OfType<IrCall>().Single();
      Assert.That((call.Callee as IrFunction)?.Name, Is.EqualTo("llvm.memset.p0.i32"));
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(2L * trips));
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FillLoop_GivenConditionalStore_ThenItIsNotPromotedToMemset() {
    var module = new IrModule("test");
    var condition = new IrArgument(IrType.I1, 0);
    var fn = module.AddFunction(new IrFunction("fill_if", IrType.Void, [condition]));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var target = pre.Append(new IrAlloca(IrType.I8) { Count = 6 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var storeBlock = fn.AddBlock(new IrBasicBlock("store"));
    var skipBlock = fn.AddBlock(new IrBasicBlock("skip"));
    body.Append(new IrCondBr(condition, storeBlock, skipBlock));
    var targetAt = storeBlock.Append(new IrGep(target, counter, IrType.I8));
    storeBlock.Append(new IrStore(new IrConstantInt(IrType.I8, 0x5a), targetAt));
    storeBlock.Append(new IrBr(latch));
    skipBlock.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.Zero);
    Assert.That(module.FindFunction("llvm.memset.p0.i32"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FillLoop_GivenAnEarlyExit_ThenItIsNotPromotedToMemset() {
    var module = new IrModule("test");
    var condition = new IrArgument(IrType.I1, 0);
    var fn = module.AddFunction(new IrFunction("fill_until", IrType.Void, [condition]));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var target = pre.Append(new IrAlloca(IrType.I8) { Count = 6 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var storeBlock = fn.AddBlock(new IrBasicBlock("store"));
    body.Append(new IrCondBr(condition, storeBlock, exit));
    var targetAt = storeBlock.Append(new IrGep(target, counter, IrType.I8));
    storeBlock.Append(new IrStore(new IrConstantInt(IrType.I8, 0x5a), targetAt));
    storeBlock.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.Zero);
    Assert.That(module.FindFunction("llvm.memset.p0.i32"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FillLoop_GivenAnInnerCycle_ThenItIsNotPromotedToMemset() {
    var module = new IrModule("test");
    var repeat = new IrArgument(IrType.I1, 0);
    var fn = module.AddFunction(new IrFunction("fill_repeat", IrType.Void, [repeat]));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var target = pre.Append(new IrAlloca(IrType.I8) { Count = 6 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var targetAt = body.Append(new IrGep(target, counter, IrType.I8));
    body.Append(new IrStore(new IrConstantInt(IrType.I8, 0x5a), targetAt));
    body.Append(new IrCondBr(repeat, body, latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.Zero);
    Assert.That(module.FindFunction("llvm.memset.p0.i32"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FillLoop_GivenAStoreInTheTestHeader_ThenItIsNotPromotedToMemset() {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("header_store", IrType.Void));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var target = pre.Append(new IrAlloca(IrType.I8) { Count = 7 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var targetAt = header.InsertBefore(new IrGep(target, counter, IrType.I8), header.Terminator!);
    header.InsertBefore(new IrStore(new IrConstantInt(IrType.I8, 0x5a), targetAt), header.Terminator!);
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.Zero);
    Assert.That(module.FindFunction("llvm.memset.p0.i32"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void FillLoop_GivenAnInternalBranchAfterTheStore_ThenItStillBecomesMemset() {
    var module = new IrModule("test");
    var condition = new IrArgument(IrType.I1, 0);
    var fn = module.AddFunction(new IrFunction("fill_branch", IrType.Void, [condition]));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var target = pre.Append(new IrAlloca(IrType.I8) { Count = 6 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var left = fn.AddBlock(new IrBasicBlock("left"));
    var right = fn.AddBlock(new IrBasicBlock("right"));
    var targetAt = body.Append(new IrGep(target, counter, IrType.I8));
    body.Append(new IrStore(new IrConstantInt(IrType.I8, 0x5a), targetAt));
    body.Append(new IrCondBr(condition, left, right));
    left.Append(new IrBr(latch));
    right.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(1));
    Assert.That((fn.AllInstructions.OfType<IrCall>().Single().Callee as IrFunction)?.Name,
      Is.EqualTo("llvm.memset.p0.i32"));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void CopyLoop_GivenDistinctAllocations_ThenItBecomesMemcpy() {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("copy", IrType.Void));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var source = pre.Append(new IrAlloca(IrType.I8) { Count = 6 });
    var target = pre.Append(new IrAlloca(IrType.I8) { Count = 6 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var sourceAt = body.Append(new IrGep(source, counter, IrType.I8));
    var value = body.Append(new IrLoad(IrType.I8, sourceAt));
    var targetAt = body.Append(new IrGep(target, counter, IrType.I8));
    body.Append(new IrStore(value, targetAt));
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(1));
    Assert.That((fn.AllInstructions.OfType<IrCall>().Single().Callee as IrFunction)?.Name,
      Is.EqualTo("llvm.memcpy.p0.p0.i32"));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(0, 100, 100, 2, false, true)]
  [TestCase(3, 10, 12, 2, false, true)]
  [TestCase(3, 10, 9, 2, false, false)]
  [TestCase(0, 10, 20, 4, false, false)]
  [TestCase(0, 10, 20, 2, true, false)]
  [TestCase(10, 10, 20, 2, false, false)]
  public void WordCopy_GivenCountedRanges_ThenOnlySafeCopiesBecomeMemcpy(
      int start, int end, int capacity, int stride, bool alias, bool expected) {
    var module = new IrModule("wordcopy");
    var fn = module.AddFunction(new IrFunction("copy", IrType.Void));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var source = pre.Append(new IrAlloca(IrType.I16) { Count = capacity });
    var target = alias ? source : pre.Append(new IrAlloca(IrType.I16) { Count = capacity });
    var result = pre.Append(new IrAlloca(IrType.I16));
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, end);
    var index = body.Append(new IrCast(IrCastOp.SExt, counter, IrType.I32));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, index, new IrConstantInt(IrType.I32, stride)));
    var sourceAt = body.Append(new IrGep(source, offset));
    var value = body.Append(new IrLoad(IrType.I16, sourceAt));
    var targetAt = body.Append(new IrGep(target, offset));
    body.Append(new IrStore(value, targetAt));
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, end);
    counter.RemoveIncoming(pre);
    counter.AddIncoming(new IrConstantInt(IrType.I16, start), pre);
    var liveOut = exit.InsertBefore(new IrStore(counter, result), exit.Terminator!);

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var call = fn.AllInstructions.OfType<IrCall>().Single();
      Assert.That((call.Callee as IrFunction)?.Name, Is.EqualTo("llvm.memcpy.p0.p0.i32"));
      Assert.That(call.Args.ElementAt(2), Is.TypeOf<IrConstantInt>());
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(2 * (end - start)));
      Assert.That(((IrConstantInt)liveOut.Value).Value, Is.EqualTo(end));
      if (start != 0)
        foreach (var address in call.Args.Take(2).Cast<IrGep>())
          Assert.That(((IrConstantInt)address.ByteOffset).Value, Is.EqualTo(2 * start));
    } else {
      Assert.That(module.FindFunction("llvm.memcpy.p0.p0.i32"), Is.Null);
      Assert.That(liveOut.Value, Is.SameAs(counter));
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void CopyLoop_GivenTheSourceLoadInTheTestHeader_ThenItIsNotPromotedToMemcpy() {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("header_load", IrType.Void));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var source = pre.Append(new IrAlloca(IrType.I8) { Count = 7 });
    var target = pre.Append(new IrAlloca(IrType.I8) { Count = 6 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var sourceAt = header.InsertBefore(new IrGep(source, counter, IrType.I8), header.Terminator!);
    var value = header.InsertBefore(new IrLoad(IrType.I8, sourceAt), header.Terminator!);
    var targetAt = body.Append(new IrGep(target, counter, IrType.I8));
    body.Append(new IrStore(value, targetAt));
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.Zero);
    Assert.That(module.FindFunction("llvm.memcpy.p0.p0.i32"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void CopyLoop_GivenTheSameAllocationOnBothSides_ThenItIsNotGuessedNonOverlapping() {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("overlap", IrType.Void));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var buffer = pre.Append(new IrAlloca(IrType.I8) { Count = 6 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var at = body.Append(new IrGep(buffer, counter, IrType.I8));
    var value = body.Append(new IrLoad(IrType.I8, at));
    body.Append(new IrStore(value, at));
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.Zero);
    Assert.That(module.FindFunction("llvm.memcpy.p0.p0.i32"), Is.Null,
      "a declined match must not even mint an intrinsic declaration");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(0, 2, 6, false, false, "rt_memmove_forward")]
  [TestCase(2, 0, 6, false, false, null)]
  [TestCase(0, 6, 6, false, false, "llvm.memcpy.p0.p0.i32")]
  [TestCase(0, 0, 6, false, false, null)]
  [TestCase(0, 7, 6, false, false, null)]
  [TestCase(2, 0, 6, true, true, "rt_memmove_backward")]
  [TestCase(0, 2, 6, true, true, null)]
  [TestCase(6, 0, 6, true, true, "llvm.memcpy.p0.p0.i32")]
  [TestCase(0, 2, 6, false, true, "rt_memmove_forward")]
  [TestCase(0, 32767, 6, false, true, null)]
  public void CopyLoop_GivenRangesOfOneAllocation_ThenOnlySnapshotEquivalentCopiesAreRecognized(
      int targetOffset, int sourceOffset, int trips, bool descending, bool inlineOffset, string? expected) {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("overlap", IrType.Void));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var buffer = pre.Append(new IrAlloca(IrType.I8) { Count = 12 });
    var source = inlineOffset ? (IrValue)buffer
      : pre.Append(new IrGep(buffer, new IrConstantInt(IrType.I16, sourceOffset)));
    var target = inlineOffset ? (IrValue)buffer
      : pre.Append(new IrGep(buffer, new IrConstantInt(IrType.I16, targetOffset)));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var latch = fn.AddBlock(new IrBasicBlock("latch"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(descending ? IrCmpPred.Sge : IrCmpPred.Slt,
      counter, new IrConstantInt(IrType.I16, descending ? 0 : trips)));
    header.Append(new IrCondBr(test, body, exit));
    var sourceAt = body.Append(new IrGep(source, Index(sourceOffset)));
    var value = body.Append(new IrLoad(IrType.I8, sourceAt));
    var targetAt = body.Append(new IrGep(target, Index(targetOffset)));
    body.Append(new IrStore(value, targetAt));
    body.Append(new IrBr(latch));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter,
      new IrConstantInt(IrType.I16, descending ? -1 : 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, descending ? trips - 1 : 0), pre);
    counter.AddIncoming(next, latch);
    exit.Append(new IrRet());

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(expected is null ? 0 : 1));
    if (expected is not null) {
      var call = fn.AllInstructions.OfType<IrCall>().Single();
      Assert.That((call.Callee as IrFunction)?.Name, Is.EqualTo(expected));
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(trips));
    } else {
      Assert.That(module.FindFunction("rt_memmove_forward"), Is.Null);
      Assert.That(module.FindFunction("rt_memmove_backward"), Is.Null);
      Assert.That(module.FindFunction("llvm.memcpy.p0.p0.i32"), Is.Null);
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    IrValue Index(int offset) => inlineOffset && offset != 0
      ? body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, offset)))
      : counter;
  }

  [TestCase(16, false, 6, 6, true)]
  [TestCase(32, true, 6, 6, true)]
  [TestCase(64, false, 6, 6, true)]
  [TestCase(16, true, 6, 5, false)]
  [TestCase(16, false, 0, 6, false)]
  [TestCase(32, false, 16384, 16384, false)]
  public void CopyLoop_GivenContiguousWideElements_ThenOnlyProvenRangesBecomeMemcpy(
      int bits, bool byteOffset, int trips, int capacity, bool expected) {
    var type = bits switch { 16 => IrType.I16, 32 => IrType.I32, _ => IrType.I64 };
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("wide_copy", IrType.Void));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var source = pre.Append(new IrAlloca(type) { Count = capacity });
    var target = pre.Append(new IrAlloca(type) { Count = capacity });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, trips);
    IrValue index = byteOffset
      ? body.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, bits / 8)))
      : counter;
    var sourceAt = body.Append(byteOffset ? new IrGep(source, index) : new IrGep(source, index, type));
    var value = body.Append(new IrLoad(type, sourceAt));
    var targetAt = body.Append(byteOffset ? new IrGep(target, index) : new IrGep(target, index, type));
    body.Append(new IrStore(value, targetAt));
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, trips);

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var call = fn.AllInstructions.OfType<IrCall>().Single();
      Assert.That((call.Callee as IrFunction)?.Name, Is.EqualTo("llvm.memcpy.p0.p0.i32"));
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(trips * bits / 8));
    } else
      Assert.That(module.FindFunction("llvm.memcpy.p0.p0.i32"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(0x5a5a, true)]
  [TestCase(0x5a00, false)]
  [TestCase(-1, true)]
  public void FillLoop_GivenWideConstant_ThenOnlyRepeatedBytesBecomeMemset(int value, bool expected) {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("wide_fill", IrType.Void));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var target = pre.Append(new IrAlloca(IrType.I16) { Count = 6 });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, 6);
    var at = body.Append(new IrGep(target, counter, IrType.I16));
    body.Append(new IrStore(new IrConstantInt(IrType.I16, value), at));
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, 6);

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var call = fn.AllInstructions.OfType<IrCall>().Single();
      Assert.That((call.Callee as IrFunction)?.Name, Is.EqualTo("llvm.memset.p0.i32"));
      Assert.That(((IrConstantInt)call.Args.ElementAt(1)).ZeroExtended, Is.EqualTo((ulong)(value & 255)));
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(12));
    } else
      Assert.That(module.FindFunction("llvm.memset.p0.i32"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(6, 6, true)]
  [TestCase(6, 5, false)]
  [TestCase(0, 6, false)]
  public void CompareLoop_GivenEarlyByteInequalityExit_ThenItUsesTheMemoryComparison(
      int trips, int capacity, bool expected) {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("equal", IrType.I1));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var left = pre.Append(new IrAlloca(IrType.I8) { Count = capacity });
    var right = pre.Append(new IrAlloca(IrType.I8) { Count = capacity });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, trips);
    var a = body.Append(new IrLoad(IrType.I8, body.Append(new IrGep(left, counter))));
    var b = body.Append(new IrLoad(IrType.I8, body.Append(new IrGep(right, counter))));
    var equal = body.Append(new IrCmp(IrCmpPred.Eq, a, b));
    body.Append(new IrCondBr(equal, latch, exit));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), pre);
    counter.AddIncoming(next, latch);
    var result = exit.AppendPhi(new IrPhi(IrType.I1));
    result.AddIncoming(new IrConstantInt(IrType.I1, 1), header);
    result.AddIncoming(new IrConstantInt(IrType.I1, 0), body);
    exit.Append(new IrRet(result));

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(expected ? 1 : 0));
    if (expected)
      Assert.That((fn.AllInstructions.OfType<IrCall>().Single().Callee as IrFunction)?.Name,
        Is.EqualTo("rt_mem_compare"));
    else
      Assert.That(module.FindFunction("rt_mem_compare"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(0, 0, 6, 6, true)]
  [TestCase(255, 0, 6, 6, true)]
  [TestCase(42, 2, 6, 6, true)]
  [TestCase(0, 0, 6, 5, false)]
  [TestCase(0, 0, 0, 6, false)]
  public void ScanLoop_GivenBoundedFirstMatch_ThenTheRuntimeReturnsTheOriginalIndex(
      int needle, int start, int end, int capacity, bool expected) {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("scan", IrType.I16));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var buffer = pre.Append(new IrAlloca(IrType.I8) { Count = capacity });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, end);
    var value = body.Append(new IrLoad(IrType.I8, body.Append(new IrGep(buffer, counter))));
    var found = body.Append(new IrCmp(IrCmpPred.Eq, value, new IrConstantInt(IrType.I8, needle)));
    body.Append(new IrCondBr(found, exit, latch));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, start), pre);
    counter.AddIncoming(next, latch);
    exit.Append(new IrRet(counter));

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var call = fn.AllInstructions.OfType<IrCall>().Single();
      Assert.That((call.Callee as IrFunction)?.Name, Is.EqualTo("rt_mem_scan"));
      Assert.That(((IrConstantInt)call.Args.ElementAt(1)).ZeroExtended, Is.EqualTo((ulong)needle));
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(end - start));
      Assert.That(fn.Blocks, Has.Count.EqualTo(2));
    } else
      Assert.That(module.FindFunction("rt_mem_scan"), Is.Null);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(16, 16, false, true)]
  [TestCase(32, 20, false, true)]
  [TestCase(16, 15, false, false)]
  [TestCase(16, 16, true, false)]
  [TestCase(16, 0, false, false)]
  public void PowerLoop_GivenInvariantIntegerFactor_ThenOnlyUnobservedLongRecurrencesUsePower(
      int bits, int trips, bool observeIntermediate, bool expected) {
    var module = new IrModule("test");
    var type = bits == 16 ? IrType.I16 : IrType.I32;
    var factor = new IrArgument(type, 0);
    var fn = module.AddFunction(new IrFunction("power", type, [factor]));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var output = pre.Append(new IrAlloca(type));
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, trips);
    var accumulator = header.AppendPhi(new IrPhi(type));
    var product = body.Append(new IrBinary(IrBinaryOp.Mul, accumulator, factor));
    if (observeIntermediate)
      body.Append(new IrStore(product, output));
    body.Append(new IrBr(latch));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), pre);
    counter.AddIncoming(next, latch);
    accumulator.AddIncoming(new IrConstantInt(type, 3), pre);
    accumulator.AddIncoming(product, latch);
    exit.Append(new IrRet(accumulator));

    Assert.That(LibraryCallRecognition.Run(module), Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      var call = fn.AllInstructions.OfType<IrCall>().Single();
      Assert.That((call.Callee as IrFunction)?.Name, Is.EqualTo("pb_o0330_mul_pow"));
      Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(trips));
      Assert.That(fn.Blocks, Has.Count.EqualTo(2));
    } else
      Assert.That(module.FindFunction("pb_o0330_mul_pow"), Is.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Memcpy_GivenSixConstantBytesOn8086_ThenTheCallUsesThreeWordMoves() {
    var fn = MemcpyFunction(6);

    Assert.That(MemoryRoutineSpecialization.Run(fn, _baseline), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
    var loads = fn.AllInstructions.OfType<IrLoad>().ToList();
    var stores = fn.AllInstructions.OfType<IrStore>().ToList();
    Assert.That(loads.Count, Is.EqualTo(3));
    Assert.That(stores.Count, Is.EqualTo(3));
    Assert.That(loads.All(load => Equals(load.Type, IrType.I16)), Is.True);
    Assert.That(stores.All(store => Equals(store.Value.Type, IrType.I16)), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Memcpy_GivenSevenConstantBytesOn8086_ThenTheRuntimeFormSurvives() {
    var fn = MemcpyFunction(7);

    Assert.That(MemoryRoutineSpecialization.Run(fn, _baseline), Is.Zero);
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Memcpy_GivenTargetlessRun_ThenItUsesThe8086BaselinePolicy() {
    var fn = MemcpyFunction(7);

    Assert.That(MemoryRoutineSpecialization.Run(fn), Is.Zero,
      "the compatibility overload must not silently assume a newer target");
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Memcpy_GivenEightBytesOn286_ThenFourWordMovesFitButNineBytesDoNot() {
    var accepted = MemcpyFunction(8);
    var refused = MemcpyFunction(9);

    Assert.That(MemoryRoutineSpecialization.Run(accepted, _speed286), Is.EqualTo(1));
    var loads = accepted.AllInstructions.OfType<IrLoad>().ToList();
    Assert.That(loads, Has.Count.EqualTo(4));
    Assert.That(loads.All(load => Equals(load.Type, IrType.I16)), Is.True);
    Assert.That(MemoryRoutineSpecialization.Run(refused, _speed286), Is.Zero);
    Assert.That(refused.AllInstructions.OfType<IrCall>(), Has.Exactly(1).Items);
    Assert.That(IrVerifier.Verify(accepted), Is.Empty);
    Assert.That(IrVerifier.Verify(refused), Is.Empty);
  }

  [Test]
  public void Memcpy_GivenSevenBytesOn386_ThenThePlanIsDwordWordByte() {
    var fn = MemcpyFunction(7);

    Assert.That(MemoryRoutineSpecialization.Run(fn, _speed386), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrLoad>().Select(load => load.Type),
      Is.EqualTo(new[] { IrType.I32, IrType.I16, IrType.I8 }));
    Assert.That(fn.AllInstructions.OfType<IrStore>().Select(store => store.Value.Type),
      Is.EqualTo(new[] { IrType.I32, IrType.I16, IrType.I8 }));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Memcpy_Given386Boundary_ThenSixteenBytesFitAndSeventeenDoNot() {
    var accepted = MemcpyFunction(16);
    var refused = MemcpyFunction(17);

    Assert.That(MemoryRoutineSpecialization.Run(accepted, _speed386), Is.EqualTo(1));
    Assert.That(accepted.AllInstructions.OfType<IrLoad>().ToList(),
      Has.Count.EqualTo(4).And.All.Matches<IrLoad>(load => Equals(load.Type, IrType.I32)));
    Assert.That(MemoryRoutineSpecialization.Run(refused, _speed386), Is.Zero);
    Assert.That(refused.AllInstructions.OfType<IrCall>(), Has.Exactly(1).Items);
    Assert.That(IrVerifier.Verify(accepted), Is.Empty);
    Assert.That(IrVerifier.Verify(refused), Is.Empty);
  }

  [Test]
  public void Memcpy_GivenP6SpeedVersusSize_ThenTheSizeBudgetRefusesTheFifthDword() {
    var speed = MemcpyFunction(20);
    var size = MemcpyFunction(20);

    Assert.That(MemoryRoutineSpecialization.Run(speed, _speedP6), Is.EqualTo(1));
    Assert.That(speed.AllInstructions.OfType<IrLoad>().ToList(),
      Has.Count.EqualTo(5).And.All.Matches<IrLoad>(load => Equals(load.Type, IrType.I32)));
    Assert.That(MemoryRoutineSpecialization.Run(size, _sizeP6), Is.Zero);
    Assert.That(size.AllInstructions.OfType<IrCall>(), Has.Exactly(1).Items);
    Assert.That(IrVerifier.Verify(speed), Is.Empty);
    Assert.That(IrVerifier.Verify(size), Is.Empty);
  }

  [Test]
  public void Memcpy_GivenVolatileFlag_ThenTheRuntimeFormSurvives() {
    var fn = MemcpyFunction(2, isVolatile: true);

    Assert.That(MemoryRoutineSpecialization.Run(fn, _speed386), Is.Zero);
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Memset_GivenEightConstantBytesOn8086_ThenTheCallUsesFourWordStores() {
    var fn = MemsetFunction(8, new IrConstantInt(IrType.I8, 0x5a));

    Assert.That(MemoryRoutineSpecialization.Run(fn, _baseline), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
    var stores = fn.AllInstructions.OfType<IrStore>().ToList();
    Assert.That(stores.Count, Is.EqualTo(4));
    Assert.That(stores.All(store => Equals(store.Value.Type, IrType.I16)), Is.True);
    Assert.That(stores.All(store => store.Value is IrConstantInt constant && constant.ZeroExtended == 0x5a5aUL), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Memset_Given386Boundary_ThenThirtyTwoConstantBytesUseDwordsAndThirtyThreeRemainRuntime() {
    var accepted = MemsetFunction(32, new IrConstantInt(IrType.I8, 0x5a));
    var refused = MemsetFunction(33, new IrConstantInt(IrType.I8, 0x5a));

    Assert.That(MemoryRoutineSpecialization.Run(accepted, _speed386), Is.EqualTo(1));
    var stores = accepted.AllInstructions.OfType<IrStore>().ToList();
    Assert.That(stores, Has.Count.EqualTo(8));
    Assert.That(stores.All(store => Equals(store.Value.Type, IrType.I32)), Is.True);
    Assert.That(stores.All(store => store.Value is IrConstantInt constant
      && constant.ZeroExtended == 0x5a5a5a5aUL), Is.True);
    Assert.That(MemoryRoutineSpecialization.Run(refused, _speed386), Is.Zero);
    Assert.That(refused.AllInstructions.OfType<IrCall>(), Has.Exactly(1).Items);
    Assert.That(IrVerifier.Verify(accepted), Is.Empty);
    Assert.That(IrVerifier.Verify(refused), Is.Empty);
  }

  [Test]
  public void Memset_GivenFourDynamicBytesOnP6_ThenTheCallKeepsByteStores() {
    var (fn, fill) = DynamicMemsetFunction(4);

    Assert.That(MemoryRoutineSpecialization.Run(fn, _speedP6), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
    var stores = fn.AllInstructions.OfType<IrStore>().ToList();
    Assert.That(stores.Count, Is.EqualTo(4));
    Assert.That(stores.All(store => ReferenceEquals(store.Value, fill)), Is.True,
      "a dynamic byte must not grow arithmetic just to synthesize a repeated word or dword");
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Memset_GivenFiveDynamicBytesOnP6_ThenTheRuntimeFormSurvives() {
    var (fn, _) = DynamicMemsetFunction(5);

    Assert.That(MemoryRoutineSpecialization.Run(fn, _speedP6), Is.Zero,
      "the target's larger constant-fill budget must not leak into dynamic-byte fills");
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static IrFunction MemcpyFunction(int size, bool isVolatile = false) {
    var memcpy = new IrFunction("llvm.memcpy.p0.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var fn = new IrFunction($"copy_{size}", IrType.Void);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var source = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    var target = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    entry.Append(new IrCall(IrType.Void, memcpy, [target, source,
      new IrConstantInt(IrType.I32, size), new IrConstantInt(IrType.I1, isVolatile ? 1 : 0)]));
    entry.Append(new IrRet());
    return fn;
  }

  private static IrFunction MemsetFunction(int size, IrValue fill) {
    var memset = new IrFunction("llvm.memset.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I8, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var fn = new IrFunction($"fill_{size}", IrType.Void);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var target = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    entry.Append(new IrCall(IrType.Void, memset, [target, fill,
      new IrConstantInt(IrType.I32, size), new IrConstantInt(IrType.I1, 0)]));
    entry.Append(new IrRet());
    return fn;
  }

  private static (IrFunction Function, IrLoad Fill) DynamicMemsetFunction(int size) {
    var memset = new IrFunction("llvm.memset.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I8, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var fn = new IrFunction($"dynamic_fill_{size}", IrType.Void);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var fillCell = entry.Append(new IrAlloca(IrType.I8));
    var fill = entry.Append(new IrLoad(IrType.I8, fillCell));
    var target = entry.Append(new IrAlloca(IrType.I8) { Count = size });
    entry.Append(new IrCall(IrType.Void, memset, [target, fill,
      new IrConstantInt(IrType.I32, size), new IrConstantInt(IrType.I1, 0)]));
    entry.Append(new IrRet());
    return (fn, fill);
  }

  private static void BuildFillLoop(IrFunction fn, IrValue value, int trips) {
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var target = pre.Append(new IrAlloca(IrType.I8) { Count = trips });
    var (header, body, latch, exit, counter) = LoopSkeleton(fn, pre, trips);
    var targetAt = body.Append(new IrGep(target, counter, IrType.I8));
    body.Append(new IrStore(value, targetAt));
    body.Append(new IrBr(latch));
    FinishLoop(header, latch, exit, counter, pre, trips);
  }

  private static (IrBasicBlock Header, IrBasicBlock Body, IrBasicBlock Latch, IrBasicBlock Exit, IrPhi Counter)
      LoopSkeleton(IrFunction fn, IrBasicBlock pre, int trips) {
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var latch = fn.AddBlock(new IrBasicBlock("latch"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, trips)));
    header.Append(new IrCondBr(test, body, exit));
    return (header, body, latch, exit, counter);
  }

  private static void FinishLoop(IrBasicBlock header, IrBasicBlock latch, IrBasicBlock exit, IrPhi counter,
      IrBasicBlock pre, int trips) {
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), pre);
    counter.AddIncoming(next, latch);
    exit.Append(new IrRet());
  }
}
