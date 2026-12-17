using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class VectorReductionTests {

  [TestCase(7, 2, false)]
  [TestCase(8, 2, true)]
  [TestCase(11, 2, true)]
  [TestCase(64, 4, false)]
  public void Run_GivenWordReduction_ThenRespectsTripAndStride(int count, int stride, bool expected) {
    var fn = Build(count, stride);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(PackedLoopVectorization.Run(fn, 8), Is.EqualTo(expected ? 1 : 0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var calls = fn.AllInstructions.OfType<IrCall>().ToArray();
    Assert.That(calls.Length, Is.EqualTo(expected ? 1 : 0));
    if (expected) {
      Assert.That(calls[0].Callee, Is.TypeOf<IrFunction>());
      Assert.That(((IrFunction)calls[0].Callee).Name, Is.EqualTo("rt_packed16_sum"));
      Assert.That(calls[0].Args.Last(), Is.TypeOf<IrConstantInt>());
      Assert.That(((IrConstantInt)calls[0].Args.Last()).Value, Is.EqualTo(count));
    }
  }

  private static IrFunction Build(int count, int stride) {
    var module = new IrModule("reduction");
    var fn = module.AddFunction(new IrFunction("sum", IrType.I16));
    var array = module.AddGlobal(new IrGlobalVariable("words", IrType.I16) { Count = count * 2 });
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var sum = header.AppendPhi(new IrPhi(IrType.I16));
    var compare = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, count)));
    header.Append(new IrCondBr(compare, body, exit));
    var wide = body.Append(new IrCast(IrCastOp.SExt, counter, IrType.I32));
    var offset = body.Append(new IrBinary(IrBinaryOp.Mul, wide, new IrConstantInt(IrType.I32, stride)));
    var address = body.Append(new IrGep(array, offset));
    var word = body.Append(new IrLoad(IrType.I16, address));
    var update = body.Append(new IrBinary(IrBinaryOp.Add, word, sum));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(header));
    var result = exit.Append(new IrBinary(IrBinaryOp.Add, sum, counter));
    exit.Append(new IrRet(result));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    sum.AddIncoming(new IrConstantInt(IrType.I16, 1234), entry);
    sum.AddIncoming(update, body);
    return fn;
  }
}
