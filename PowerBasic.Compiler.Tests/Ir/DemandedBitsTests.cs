using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class DemandedBitsTests {

  [TestCase(IrBinaryOp.And, 0x123400FFL)]
  [TestCase(IrBinaryOp.Or, 0x7FFF0000L)]
  [TestCase(IrBinaryOp.Xor, 0x7FFF0000L)]
  public void Run_GivenOperationOnlyTouchesDiscardedBits_ThenTruncReadsOriginalValue(
      IrBinaryOp op, long constant) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var function = new IrFunction("f", IrType.I8, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var operation = builder.Binary(op, x, new IrConstantInt(IrType.I32, constant));
    var trunc = builder.Trunc(operation, IrType.I8);
    builder.Ret(trunc);

    var changes = DemandedBits.Run(function);

    Assert.That(changes, Is.EqualTo(1));
    Assert.That(trunc.Value, Is.SameAs(x));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenConstantOnLeft_ThenCommutativeDiscardedBitsStillDisappear() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var function = new IrFunction("f", IrType.I8, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var operation = builder.Or(new IrConstantInt(IrType.I32, 0x7FFF0000), x);
    var trunc = builder.Trunc(operation, IrType.I8);
    builder.Ret(trunc);

    Assert.That(DemandedBits.Run(function), Is.EqualTo(1));
    Assert.That(trunc.Value, Is.SameAs(x));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenOperationTouchesDemandedBit_ThenItIsPreserved() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var function = new IrFunction("f", IrType.I8, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var operation = builder.Xor(x, new IrConstantInt(IrType.I32, 1));
    var trunc = builder.Trunc(operation, IrType.I8);
    builder.Ret(trunc);

    DemandedBits.Run(function);
    Assert.That(function.AllInstructions.OfType<IrBinary>().Single().Op, Is.EqualTo(IrBinaryOp.Xor));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(IrBinaryOp.Add)]
  [TestCase(IrBinaryOp.Sub)]
  [TestCase(IrBinaryOp.Mul)]
  public void Run_GivenNarrowStoreOfArithmeticChain_ThenBothProducersNarrow(IrBinaryOp op) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var y = new IrArgument(IrType.I32, 1, "y");
    var pointer = new IrArgument(IrType.Ptr, 2, "p");
    var function = new IrFunction("f", IrType.Void, [x, y, pointer]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var first = builder.Binary(op, x, y);
    var second = builder.Binary(IrBinaryOp.Add, first, y);
    builder.Store(builder.Trunc(second, IrType.I16), pointer);
    builder.Ret();

    DemandedBits.Run(function);

    Assert.That(function.AllInstructions.OfType<IrBinary>().Select(i => i.Type.Bits),
      Is.EqualTo(new[] { 16, 16 }));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(IrBinaryOp.Shl, 4, 8)]
  [TestCase(IrBinaryOp.LShr, 4, 16)]
  [TestCase(IrBinaryOp.AShr, 4, 16)]
  [TestCase(IrBinaryOp.LShr, 28, 32)]
  public void Run_GivenConstantShift_ThenRequiredInputBitsArePreserved(IrBinaryOp op, int count, int width) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var y = new IrArgument(IrType.I32, 1, "y");
    var function = new IrFunction("f", IrType.I8, [x, y]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var sum = builder.Binary(IrBinaryOp.Add, x, y);
    var shifted = builder.Binary(op, sum, new IrConstantInt(IrType.I32, count));
    builder.Ret(builder.Trunc(shifted, IrType.I8));

    DemandedBits.Run(function);

    Assert.That(function.AllInstructions.OfType<IrBinary>().Single(i => i.Op == op).Type.Bits, Is.EqualTo(width));
    Assert.That(function.AllInstructions.OfType<IrBinary>().Single(i => i.Op == IrBinaryOp.Add).Type.Bits,
      Is.EqualTo(width));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(IrBinaryOp.SDiv)]
  [TestCase(IrBinaryOp.UDiv)]
  [TestCase(IrBinaryOp.LShr)]
  public void Run_GivenWideObservation_ThenItsProducerStaysWide(IrBinaryOp op) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var y = new IrArgument(IrType.I32, 1, "y");
    var pointer = new IrArgument(IrType.Ptr, 2, "p");
    var function = new IrFunction("f", IrType.I8, [x, y, pointer]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var sum = builder.Binary(IrBinaryOp.Add, x, y);
    builder.Store(builder.Trunc(sum, IrType.I8), pointer);
    var wide = builder.Binary(op, sum, y);
    builder.Ret(builder.Trunc(wide, IrType.I8));

    DemandedBits.Run(function);

    Assert.That(sum.Parent, Is.Not.Null);
    Assert.That(wide.Lhs, Is.SameAs(sum));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenLoopCarriedLowBits_ThenPhiAndBackedgeNarrow() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var condition = new IrArgument(IrType.I1, 1, "condition");
    var function = new IrFunction("f", IrType.I16, [x, condition]);
    var entry = function.CreateBlock("entry");
    var loop = function.CreateBlock("loop");
    var exit = function.CreateBlock("exit");
    new IrBuilder(entry).Br(loop);
    var builder = new IrBuilder(loop);
    var phi = builder.Phi(IrType.I32);
    phi.AddIncoming(x, entry);
    var next = builder.Binary(IrBinaryOp.Add, phi, new IrConstantInt(IrType.I32, 1));
    phi.AddIncoming(next, loop);
    builder.CondBr(condition, loop, exit);
    var exitBuilder = new IrBuilder(exit);
    exitBuilder.Ret(exitBuilder.Trunc(next, IrType.I16));

    DemandedBits.Run(function);

    Assert.That(loop.Phis.Single().Type.Bits, Is.EqualTo(16));
    Assert.That(function.AllInstructions.OfType<IrBinary>().Single().Type.Bits, Is.EqualTo(16));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenNonliteralNeutralMask_ThenTruncReadsOriginalValue() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var y = new IrArgument(IrType.I32, 1, "y");
    var function = new IrFunction("f", IrType.I8, [x, y]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var high = builder.Binary(IrBinaryOp.And, y, new IrConstantInt(IrType.I32, 0x7FFFFF00));
    var trunc = builder.Trunc(builder.Or(x, high), IrType.I8);
    builder.Ret(trunc);

    DemandedBits.Run(function);

    Assert.That(trunc.Value, Is.SameAs(x));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(IrCastOp.ZExt)]
  [TestCase(IrCastOp.SExt)]
  public void Run_GivenExtensionImmediatelyTruncatedToSourceWidth_ThenRoundTripVanishes(IrCastOp extensionOp) {
    var x = new IrArgument(IrType.I8, 0, "x");
    var function = new IrFunction("f", IrType.I8, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var extension = builder.Cast(extensionOp, x, IrType.I32);
    var trunc = builder.Trunc(extension, IrType.I8);
    var ret = builder.Ret(trunc);

    Assert.That(DemandedBits.Run(function), Is.EqualTo(1));
    Assert.That(ret.Value, Is.SameAs(x));
    Assert.That(trunc.Parent, Is.Null);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Standard_GivenSpeedObjective_ThenDemandedBitsRunsInsideFixpointPipeline() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var function = new IrFunction("f", IrType.I8, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var operation = builder.Or(x, new IrConstantInt(IrType.I32, 0x7FFF0000));
    builder.Ret(builder.Trunc(operation, IrType.I8));

    IrMiddleEndPipeline.Standard(optimizeForSpeed: true, includeModulePasses: false).RunToFixpoint(function);

    Assert.That(function.AllInstructions.OfType<IrBinary>(), Is.Empty);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }
}
