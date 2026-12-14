using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopFusionTests {

  private static IrConstantInt Word(long value) => new(IrType.I16, value);

  private static (IrFunction Fn, IrBasicBlock First, IrBasicBlock Second, IrPhi FirstCounter,
      IrPhi SecondCounter, IrLoad Load, IrStore Store) CreateLoops(int offset, int scale = 1,
      int secondTrips = 16, bool scalarCarry = false, int firstStart = 0, int firstTrips = 16,
      int secondStart = 0) {
    var fn = new IrFunction("f", IrType.Void);
    var entry = fn.CreateBlock("entry");
    var first = fn.CreateBlock("first");
    var firstBody = fn.CreateBlock("first.body");
    var between = fn.CreateBlock("between");
    var second = fn.CreateBlock("second");
    var secondBody = fn.CreateBlock("second.body");
    var exit = fn.CreateBlock("exit");
    var a = entry.Append(new IrAlloca(IrType.I8) { Count = 128 });
    var b = entry.Append(new IrAlloca(IrType.I8) { Count = 128 });
    entry.Append(new IrBr(first));
    var i = first.AppendPhi(new IrPhi(IrType.I16));
    var firstTest = first.Append(new IrCmp(IrCmpPred.Slt, i, Word(firstStart + firstTrips)));
    first.Append(new IrCondBr(firstTest, firstBody, between));
    var producer = new IrBuilder(firstBody);
    var firstIndex = scale == 1 ? (IrValue)i : producer.Mul(i, Word(scale));
    producer.Store(new IrConstantInt(IrType.I8, 7), producer.Gep(a, firstIndex));
    var nextI = producer.Add(i, Word(1));
    producer.Br(first);
    i.AddIncoming(Word(firstStart), entry);
    i.AddIncoming(nextI, firstBody);
    between.Append(new IrBr(second));

    var j = second.AppendPhi(new IrPhi(IrType.I16));
    var secondTest = second.Append(new IrCmp(IrCmpPred.Slt, j, Word(secondStart + secondTrips)));
    second.Append(new IrCondBr(secondTest, secondBody, exit));
    var consumer = new IrBuilder(secondBody);
    var secondIndex = scale == 1 ? (IrValue)j : consumer.Mul(j, Word(scale));
    if (offset != 0)
      secondIndex = consumer.Add(secondIndex, Word(offset));
    if (scalarCarry)
      secondIndex = consumer.Add(secondIndex, i);
    var load = consumer.Load(IrType.I8, consumer.Gep(a, secondIndex));
    var store = consumer.Store(load, consumer.Gep(b, j));
    var nextJ = consumer.Add(j, Word(1));
    consumer.Br(second);
    j.AddIncoming(Word(secondStart), between);
    j.AddIncoming(nextJ, secondBody);
    var tail = new IrBuilder(exit);
    tail.Store(i, tail.Gep(b, Word(64)));
    tail.Store(j, tail.Gep(b, Word(66)));
    tail.Ret();
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return (fn, first, second, i, j, load, store);
  }

  [TestCase(0, 1)]
  [TestCase(0, 2)]
  [TestCase(1, 2)] // odd bytes are independent of even producer bytes
  public void Run_GivenCompatibleAccesses_ThenOneLoopPreservesBothCounters(int offset, int scale) {
    var fixture = CreateLoops(offset, scale);

    Assert.That(LoopFusion.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.Multiple(() => {
      Assert.That(fixture.Second.Parent, Is.Null);
      Assert.That(fixture.FirstCounter.Parent, Is.SameAs(fixture.First));
      Assert.That(fixture.SecondCounter.Parent, Is.Null);
      Assert.That(fixture.Fn.Blocks.Last().Instructions.OfType<IrStore>().Select(s => s.Value),
        Is.All.SameAs(fixture.FirstCounter));
      Assert.That(fixture.Load.Parent, Is.SameAs(fixture.Store.Parent));
      Assert.That(fixture.Fn.Blocks.Count(block => block.Terminator is IrCondBr), Is.EqualTo(1));
    });
    Assert.That(LoopFusion.Run(fixture.Fn), Is.Zero);
  }

  [Test]
  public void Run_GivenEqualTripsWithDifferentProgressions_ThenRetainsIndependentCounters() {
    var fixture = CreateLoops(-1, scale: 2, secondStart: 1);

    Assert.That(LoopFusion.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.Multiple(() => {
      Assert.That(fixture.Second.Parent, Is.Null);
      Assert.That(fixture.SecondCounter.Parent, Is.SameAs(fixture.First));
      Assert.That(fixture.Fn.Blocks.Last().Instructions.OfType<IrStore>().Select(s => s.Value),
        Is.EqualTo(new IrValue[] { fixture.FirstCounter, fixture.SecondCounter }));
    });
  }

  [TestCase(0, 16, 4, 8)]
  [TestCase(4, 8, 0, 16)]
  public void Run_GivenAlignedContainedRanges_ThenGuardedFusionPreservesBothFinalValues(
      int firstStart, int firstTrips, int secondStart, int secondTrips) {
    var fixture = CreateLoops(0, secondTrips: secondTrips, firstStart: firstStart,
      firstTrips: firstTrips, secondStart: secondStart);
    var exit = fixture.Fn.Blocks.Last();

    Assert.That(LoopFusion.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.Multiple(() => {
      Assert.That(fixture.Second.Parent, Is.Null);
      Assert.That(exit.Instructions.OfType<IrStore>().Select(s => ((IrConstantInt)s.Value).Value),
        Is.EqualTo(new long[] { firstStart + firstTrips, secondStart + secondTrips }));
      Assert.That(fixture.Fn.Blocks.Count(block => block.Terminator is IrCondBr), Is.EqualTo(2));
    });
  }

  [TestCase(1, 16, false, 0)] // consumer reads a future producer element
  [TestCase(0, 17, false, 2)] // overlapping but non-contained schedules
  [TestCase(0, 16, true, 0)] // first counter's final value is needed by the second body
  [TestCase(1, 8, false, 4)] // a subrange cannot read a future producer element either
  public void Run_GivenUnprovedLegality_ThenLoopsStaySeparate(int offset, int trips, bool carry, int start) {
    var fixture = CreateLoops(offset, secondTrips: trips, scalarCarry: carry, secondStart: start);

    Assert.That(LoopFusion.Run(fixture.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.That(fixture.Second.Parent, Is.SameAs(fixture.Fn));
  }
}
