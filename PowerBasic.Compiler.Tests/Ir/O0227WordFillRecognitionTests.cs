using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0227WordFillRecognitionTests {

  [TestCase(2, 102, 104, 1, 2, false, true)]
  [TestCase(-1, 99, 104, 1, 2, false, false)]
  [TestCase(2, 104, 104, 1, 2, false, false)]
  [TestCase(2, 102, 104, 2, 2, false, false)]
  [TestCase(2, 102, 208, 1, 4, false, false)]
  [TestCase(2, 102, 104, 1, 2, true, false)]
  public void Run_GivenCountedStoreLoop_ThenRequiresAContiguousInBoundsSingleStore(int start, int end,
      int count, int step, int stride, bool extraStore, bool expected) {
    var module = new IrModule("test");
    var fn = module.AddFunction(new IrFunction("fill", IrType.I16));
    var pre = fn.AddBlock(new IrBasicBlock("pre"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var latch = fn.AddBlock(new IrBasicBlock("latch"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    var array = pre.Append(new IrAlloca(IrType.I16) { Count = count });
    pre.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(IrCmpPred.Sle, counter, new IrConstantInt(IrType.I16, end)));
    header.Append(new IrCondBr(test, body, exit));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, stride)));
    var address = body.Append(new IrGep(array, offset));
    body.Append(new IrStore(new IrConstantInt(IrType.I16, 0x1234), address));
    if (extraStore)
      body.Append(new IrStore(new IrConstantInt(IrType.I16, 0x5678), array));
    body.Append(new IrBr(latch));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, step)));
    latch.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, start), pre);
    counter.AddIncoming(next, latch);
    var ret = exit.Append(new IrRet(counter));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    Assert.That(LibraryCallRecognition.RunWordFills(module), Is.EqualTo(expected ? 1 : 0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    if (!expected) {
      Assert.That(fn.Blocks, Does.Contain(header));
      return;
    }

    var call = fn.AllInstructions.OfType<IrCall>().Single();
    Assert.That(call.Callee, Is.SameAs(module.FindFunction("rt_memfill16")));
    Assert.That(call.Args.ElementAt(0), Is.TypeOf<IrGep>());
    Assert.That(((IrConstantInt)((IrGep)call.Args.ElementAt(0)).ByteOffset).Value, Is.EqualTo(start * 2));
    Assert.That(((IrConstantInt)call.Args.ElementAt(1)).Value, Is.EqualTo(0x1234));
    Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(end - start + 1));
    Assert.That(((IrConstantInt)ret.Value!).Value, Is.EqualTo(end + 1));
    Assert.That(fn.Blocks, Does.Not.Contain(header));
  }
}
