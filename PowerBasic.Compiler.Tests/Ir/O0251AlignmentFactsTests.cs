using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0251AlignmentFactsTests {

  [TestCase(16, 0, true, "rt_packed16_add_aligned")]
  [TestCase(16, 2, true, "rt_packed16_add")]
  [TestCase(16, 0, false, "rt_packed16_add")]
  [TestCase(32, 0, true, "rt_packed16_add")]
  public void GivenAlignmentFacts_WhenVectorizing_ThenSelectsLegalEntry(
      int width, int displacement, bool proven, string expected) {
    var module = new IrModule("alignment");
    var fn = module.AddFunction(new IrFunction("work", IrType.Void));
    var entry = fn.CreateBlock("entry");
    var preheader = fn.CreateBlock("preheader");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var array = entry.Append(new IrAlloca(IrType.I16) { Count = 128 });
    if (proven) {
      var bits = entry.Append(new IrCast(IrCastOp.PtrToInt, array, IrType.U16));
      var low = entry.Append(new IrBinary(IrBinaryOp.And, bits, new IrConstantInt(IrType.U16, 63)));
      var aligned = entry.Append(new IrCmp(IrCmpPred.Eq, low, new IrConstantInt(IrType.U16, 0)));
      entry.Append(new IrCondBr(aligned, preheader, exit));
    } else
      entry.Append(new IrBr(preheader));
    preheader.Append(new IrBr(head));
    var counter = head.AppendPhi(new IrPhi(IrType.I16));
    var test = head.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 64)));
    head.Append(new IrCondBr(test, body, exit));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, counter, new IrConstantInt(IrType.I16, 2)));
    var displaced = body.Append(new IrBinary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I16, displacement)));
    var address = body.Append(new IrGep(array, displaced));
    var left = body.Append(new IrLoad(IrType.I16, address));
    var right = body.Append(new IrLoad(IrType.I16, address));
    var sum = body.Append(new IrBinary(IrBinaryOp.Add, left, right));
    body.Append(new IrStore(sum, address));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(head));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), preheader);
    counter.AddIncoming(next, body);
    exit.Append(new IrRet());

    Assert.That(PackedLoopVectorization.Run(fn, width), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(preheader.Instructions.OfType<IrCall>().Single().Callee, Is.TypeOf<IrFunction>());
    Assert.That(((IrFunction)preheader.Instructions.OfType<IrCall>().Single().Callee).Name, Is.EqualTo(expected));
  }
}
