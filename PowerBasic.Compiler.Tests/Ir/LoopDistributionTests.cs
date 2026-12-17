using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopDistributionTests {

  private sealed record Fixture(IrFunction Function, IrBasicBlock Header, IrBasicBlock Body,
    IrBasicBlock Exit, IrPhi Counter, IrPhi Result, IrStore First, IrStore Second);

  private static Fixture Create(bool backward = false, bool trap = false, bool opaque = false, int trips = 32, bool separateLatch = false, bool carried = false, bool pressure = false) {
    var fn = new IrFunction("f", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var latch = separateLatch ? fn.CreateBlock("latch") : body;
    var exit = fn.CreateBlock("exit");
    var a = entry.Append(new IrAlloca(IrType.I16) { Count = 64 });
    var b = entry.Append(new IrAlloca(IrType.I16) { Count = 64 });
    var c = entry.Append(new IrAlloca(IrType.I16) { Count = 64 });
    var d = entry.Append(new IrAlloca(IrType.I16) { Count = 64 });
    entry.Append(new IrBr(header));
    var i = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, i, new IrConstantInt(IrType.I16, trips + 1)));
    header.Append(new IrCondBr(test, body, exit));
    var builder = new IrBuilder(body);
    var offset = builder.Mul(i, new IrConstantInt(IrType.I16, 2));
    var previous = backward ? builder.Add(offset, new IrConstantInt(IrType.I16, -2)) : offset;
    var left = builder.Load(IrType.I16, builder.Gep(backward ? d : a, previous));
    var right = builder.Load(IrType.I16, builder.Gep(b, offset));
    IrValue value = builder.Add(left, right);
    IrValue? pressureValue = null;
    if (pressure) {
      // Keep several independently computed values live across the first store.
      var firstExtra = builder.Load(IrType.I16, builder.Gep(a, offset));
      var secondLeft = builder.Load(IrType.I16, builder.Gep(b, offset));
      var secondRight = builder.Load(IrType.I16, builder.Gep(a, offset));
      var secondExtra = builder.Load(IrType.I16, builder.Gep(b, offset));
      value = builder.Add(value, firstExtra);
      pressureValue = builder.Add(builder.Add(secondLeft, secondRight), secondExtra);
    }
    var first = builder.Store(value, builder.Gep(c, offset));
    IrValue other = pressureValue ?? i;
    if (carried) {
      var prior = builder.Add(offset, new IrConstantInt(IrType.I16, -2));
      var previousValue = builder.Load(IrType.I16, builder.Gep(d, prior));
      other = builder.Add(previousValue, builder.Load(IrType.I16, builder.Gep(a, offset)));
    }
    if (trap)
      other = body.Append(new IrBinary(IrBinaryOp.SDiv, i, left));
    if (opaque)
      body.Append(new IrCall(IrType.Void, new IrFunction("opaque", IrType.Void), []));
    var second = builder.Store(other, builder.Gep(d, offset));
    if (separateLatch)
      builder.Br(latch);
    var increment = new IrBuilder(latch);
    var next = increment.Add(i, new IrConstantInt(IrType.I16, 1));
    increment.Br(header);
    i.AddIncoming(new IrConstantInt(IrType.I16, 1), entry);
    i.AddIncoming(next, latch);
    var result = exit.AppendPhi(new IrPhi(IrType.I16));
    result.AddIncoming(i, header);
    new IrBuilder(exit).Ret(result);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return new(fn, header, body, exit, i, result, first, second);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Loop_GivenIndependentStores_ThenTwoLoopsPreserveExitValue(bool separateLatch) {
    var fixture = Create(separateLatch: separateLatch);
    Assert.That(LoopDistribution.Run(fixture.Function), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    Assert.That(fixture.Function.Blocks.Count(b => b.Terminator is IrCondBr), Is.EqualTo(2));
    Assert.That(fixture.Function.AllInstructions.OfType<IrStore>().Count(), Is.EqualTo(2));
    Assert.That(fixture.First.Parent, Is.SameAs(fixture.Body));
    Assert.That(fixture.Second.Parent, Is.Null);
    Assert.That(fixture.Result.IncomingBlocks.Single(), Is.Not.SameAs(fixture.Header));
    Assert.That(fixture.Result.Operands.Single(), Is.SameAs(fixture.Counter));
    Assert.That(LoopDistribution.Run(fixture.Function), Is.Zero);
  }

  [Test]
  public void Loop_GivenHighLiveValuePressure_ThenFissionReducesTheLiveSets() {
    var fixture = Create(pressure: true);
    Assert.That(LoopDistribution.Run(fixture.Function), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    Assert.That(fixture.Function.Blocks.Count(b => b.Terminator is IrCondBr), Is.EqualTo(2));
    Assert.That(fixture.Function.Blocks.Where(b => b.Instructions.OfType<IrStore>().Any())
      .Select(b => b.Instructions.OfType<IrLoad>().Count()), Is.EquivalentTo(new[] { 3, 3 }));
  }

  [Test]
  public void Loop_GivenVectorCandidateAndCarriedRecurrence_ThenOnlyIndependentLoopVectorizes() {
    var fixture = Create(carried: true);
    var module = new IrModule("distribution");
    module.AddFunction(fixture.Function);

    Assert.That(PackedLoopVectorization.Run(fixture.Function, 16), Is.Zero);
    Assert.That(LoopDistribution.Run(fixture.Function), Is.EqualTo(1));
    Assert.That(PackedLoopVectorization.Run(fixture.Function, 16), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(fixture.Function.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(1));
    Assert.That(fixture.Function.Blocks.Count(b => b.Terminator is IrCondBr), Is.EqualTo(1));
  }

  [TestCase(true, false, false, 32, TestName = "Loop_GivenBackwardDependence_ThenDeclines")]
  [TestCase(false, true, false, 32, TestName = "Loop_GivenPotentialTrap_ThenDeclines")]
  [TestCase(false, false, true, 32, TestName = "Loop_GivenOpaqueCall_ThenDeclines")]
  [TestCase(false, false, false, 64, TestName = "Loop_GivenOutOfBoundsAccess_ThenDeclines")]
  [TestCase(false, false, false, 1, TestName = "Loop_GivenShortTripCount_ThenDeclines")]
  [TestCase(false, false, false, 0, TestName = "Loop_GivenZeroTripCount_ThenDeclines")]
  public void Loop_GivenUnsafeOrUnprofitablePartition_ThenDeclines(bool backward, bool trap, bool opaque, int trips) {
    var fixture = Create(backward, trap, opaque, trips);
    Assert.That(LoopDistribution.Run(fixture.Function), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    Assert.That(fixture.Second.Parent, Is.SameAs(fixture.Body));
  }
}
