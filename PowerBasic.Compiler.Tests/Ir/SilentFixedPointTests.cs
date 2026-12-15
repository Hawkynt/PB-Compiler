using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class SilentFixedPointTests {
  [TestCase(0.25, true)]
  [TestCase(0.01, false)]
  [TestCase(1024.25, false)]
  [TestCase(-0.25, false)]
  public void Chain_GivenScaledIntegerInput_ThenOnlyExactChainsAreRecovered(double factor, bool expected) {
    var a = new IrArgument(IrType.I16, 0);
    var fn = new IrFunction("f", IrType.F32, [a]);
    var block = fn.CreateBlock("entry");
    var input = block.Append(new IrCast(IrCastOp.SIToFP, a, IrType.F32));
    var product = block.Append(new IrBinary(IrBinaryOp.FMul, input, new IrConstantFloat(IrType.F32, factor)));
    var sum = block.Append(new IrBinary(IrBinaryOp.FAdd, product, new IrConstantFloat(IrType.F32, 0.5)));
    var ret = block.Append(new IrRet(sum));

    Assert.That(SilentFixedPoint.Run(fn), Is.EqualTo(expected ? 1 : 0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(ret.Value!.Type, Is.EqualTo(IrType.F32));
    Assert.That(block.Instructions.OfType<IrBinary>().Count(i => i.IsFloatOp), Is.EqualTo(expected ? 1 : 2));
    if (expected)
      Assert.That(block.Instructions.OfType<IrBinary>().Any(i => i.Op == IrBinaryOp.Add && i.Type == IrType.I32));
    else
      Assert.That(ret.Value, Is.SameAs(sum));
    Assert.That(SilentFixedPoint.Run(fn), Is.Zero);
  }

  [Test]
  public void Chain_GivenSharedIntermediateAcrossBlocks_ThenOnlyObservationsAreReconstructed() {
    var a = new IrArgument(IrType.I16, 0);
    var address = new IrArgument(IrType.Ptr, 1);
    var fn = new IrFunction("f", IrType.F32, [a, address]);
    var entry = fn.CreateBlock("entry");
    var exit = fn.CreateBlock("exit");
    var input = entry.Append(new IrCast(IrCastOp.SIToFP, a, IrType.F32));
    var product = entry.Append(new IrBinary(IrBinaryOp.FMul, input, new IrConstantFloat(IrType.F32, 0.25)));
    entry.Append(new IrBr(exit));
    var store = exit.Append(new IrStore(product, address));
    var sum = exit.Append(new IrBinary(IrBinaryOp.FAdd, product, product));
    var quotient = exit.Append(new IrBinary(IrBinaryOp.FDiv, sum, new IrConstantFloat(IrType.F32, 2)));
    var ret = exit.Append(new IrRet(quotient));

    Assert.That(SilentFixedPoint.Run(fn), Is.GreaterThan(0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(product.Parent, Is.Null);
    Assert.That(sum.Parent, Is.Null);
    Assert.That(quotient.Parent, Is.Null);
    var add = exit.Instructions.OfType<IrBinary>().Single(i => i.Op == IrBinaryOp.Add);
    Assert.That(add.Lhs, Is.SameAs(add.Rhs), "the shared numerator is computed once");
    Assert.That(store.Value.Type, Is.EqualTo(IrType.F32));
    Assert.That(ret.Value!.Type, Is.EqualTo(IrType.F32));
    Assert.That(SilentFixedPoint.Run(fn), Is.Zero);
  }

  [Test]
  public void Chain_GivenBoundedLongAndExactDecimalLiteralBits_ThenUsesSharedRangeProof() {
    var a = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("f", IrType.F32, [a]);
    var block = fn.CreateBlock("entry");
    var bounded = block.Append(new IrBinary(IrBinaryOp.And, a, new IrConstantInt(IrType.I32, 1)));
    var input = block.Append(new IrCast(IrCastOp.SIToFP, bounded, IrType.F32));
    var product = block.Append(new IrBinary(IrBinaryOp.FMul, input, new IrConstantFloat(IrType.F32, 0.01)));
    var half = block.Append(new IrBinary(IrBinaryOp.FDiv, product, new IrConstantFloat(IrType.F32, 2)));
    block.Append(new IrRet(half));

    Assert.That(SilentFixedPoint.Run(fn, new IrAnalysisManager(fn)).Changes, Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(product.Parent, Is.Null);
    Assert.That(half.Parent, Is.Null);
  }

  [TestCase(100, true)]
  [TestCase(100, false)]
  public void Accumulator_GivenCountedLoop_ThenOnlyExactRecurrencesAreRecovered(int trips, bool exact) {
    var address = new IrArgument(IrType.Ptr, 0);
    var fn = new IrFunction("f", IrType.F32, [address]);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(head));
    var counter = head.AppendPhi(new IrPhi(IrType.I16));
    var total = head.AppendPhi(new IrPhi(IrType.F32));
    var test = head.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, trips)));
    head.Append(new IrCondBr(test, body, exit));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    var sum = body.Append(new IrBinary(IrBinaryOp.FAdd, total, new IrConstantFloat(IrType.F32, exact ? 0.25 : 0.01)));
    var observation = body.Append(new IrStore(sum, address));
    body.Append(new IrBr(head));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    total.AddIncoming(new IrConstantFloat(IrType.F32, 0), entry);
    total.AddIncoming(sum, body);
    var ret = exit.Append(new IrRet(total));

    Assert.That(SilentFixedPoint.Run(fn), Is.EqualTo(exact ? 1 : 0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(head.Phis.Any(p => p.Type.IsIeeeFloat), Is.EqualTo(!exact));
    Assert.That(ret.Value!.Type, Is.EqualTo(IrType.F32));
    Assert.That(observation.Value.Type, Is.EqualTo(IrType.F32));
  }
}
