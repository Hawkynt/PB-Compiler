using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class WiderAlgorithmicIdiomTests {

  private static (IrFunction Function, IrPhi Accumulator, IrRet Result) Build(
      int seed, int factor, int offset, int trips, bool readIntermediate = false, bool wide = false, bool splitLatch = false) {
    var type = wide ? IrType.I32 : IrType.I16;
    var fn = new IrFunction("f", type);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var latch = splitLatch ? fn.CreateBlock("latch") : body;
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(head));
    var i = head.AppendPhi(new IrPhi(IrType.I16));
    var t = head.AppendPhi(new IrPhi(type));
    head.Append(new IrCondBr(head.Append(new IrCmp(IrCmpPred.Slt, i,
      new IrConstantInt(IrType.I16, trips))), body, exit));
    var product = body.Append(new IrBinary(IrBinaryOp.Mul, t, new IrConstantInt(type, factor)));
    var nextT = offset == 0 ? product
      : body.Append(new IrBinary(IrBinaryOp.Add, product, new IrConstantInt(type, offset)));
    if (readIntermediate)
      body.Append(new IrBinary(IrBinaryOp.Xor, t, new IrConstantInt(type, 1)));
    if (splitLatch)
      body.Append(new IrBr(latch));
    var nextI = latch.Append(new IrBinary(IrBinaryOp.Add, i, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(head));
    i.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    i.AddIncoming(nextI, latch);
    t.AddIncoming(new IrConstantInt(type, seed), entry);
    t.AddIncoming(nextT, latch);
    return (fn, t, exit.Append(new IrRet(t)));
  }

  [TestCase(3, 5, 0, 1000, false)]
  [TestCase(-32768, -3, 7, 101, false)]
  [TestCase(5, 0, -7, 42, false)]
  [TestCase(7, 1, 13, 1000, false)]
  [TestCase(2, -1, 5, 41, false)]
  [TestCase(2147483647, 2147483647, 17, 1000, true)]
  public void Accumulator_GivenAnExactAffineRecurrence_WhenClosed_ThenMatchesRepeatedWrapping(
      int seed, int factor, int offset, int trips, bool wide) {
    var (fn, _, result) = Build(seed, factor, offset, trips, wide: wide, splitLatch: true);
    var expected = seed;
    for (var i = 0; i < trips; ++i) {
      var next = unchecked(expected * factor + offset);
      expected = wide ? next : unchecked((short)next);
    }

    Assert.That(RecurrenceClosedForm.Run(fn), Is.EqualTo(1));
    Assert.That(result.Value, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrConstantInt)result.Value!).Value, Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(0, false)]
  [TestCase(40, true)]
  public void Accumulator_GivenZeroTripsOrAnIntermediateReader_WhenClosed_ThenKeepsTheOriginal(
      int trips, bool readIntermediate) {
    var (fn, accumulator, result) = Build(3, 5, 7, trips, readIntermediate);

    Assert.That(RecurrenceClosedForm.Run(fn), Is.Zero);
    Assert.That(result.Value, Is.SameAs(accumulator));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Accumulator_GivenSpeedIsDisabled_WhenClosed_ThenKeepsTheGeometricRecurrence() {
    var (fn, accumulator, result) = Build(3, 5, 7, 40);

    Assert.That(RecurrenceClosedForm.Run(fn, includeGeometric: false), Is.Zero);
    Assert.That(result.Value, Is.SameAs(accumulator));
  }

  [Test]
  public void Accumulator_GivenPrivateComputation_WhenClosed_ThenTheLoopCanBeDeleted() {
    var (fn, _, result) = Build(3, 5, 7, 40);

    Assert.That(RecurrenceClosedForm.Run(fn), Is.EqualTo(1));
    Assert.That(DeadLoopElimination.Run(fn), Is.EqualTo(1));
    Assert.That(result.Value, Is.TypeOf<IrConstantInt>());
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Accumulator_GivenAnInternalCycle_WhenClosed_ThenKeepsTheOriginal() {
    var (fn, accumulator, result) = Build(3, 5, 7, 40, splitLatch: true);
    var body = fn.Blocks.Single(block => block.Label == "body");
    var latch = fn.Blocks.Single(block => block.Label == "latch");
    var counter = accumulator.Parent!.Phis.First();
    body.Terminator!.EraseFromParent();
    var repeats = body.Append(new IrCmp(IrCmpPred.Eq, counter, new IrConstantInt(IrType.I16, 0)));
    body.Append(new IrCondBr(repeats, body, latch));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(RecurrenceClosedForm.Run(fn), Is.Zero);
    Assert.That(result.Value, Is.SameAs(accumulator));
  }

  [Test]
  public void Accumulator_GivenHiddenErrorControl_WhenClosed_ThenKeepsTheOriginal() {
    var (fn, accumulator, result) = Build(3, 5, 7, 40);
    fn.HasErrorHandler = true;

    Assert.That(RecurrenceClosedForm.Run(fn), Is.Zero);
    Assert.That(result.Value, Is.SameAs(accumulator));
  }
}
