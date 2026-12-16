using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopInterchangeTests {

  private sealed record Fixture(
    IrFunction Fn,
    IrBasicBlock OuterHeader,
    IrBasicBlock InnerHeader,
    IrBasicBlock Exit,
    IrPhi OuterCounter,
    IrPhi InnerCounter,
    IrStore BodyStore);

  private static Fixture CreateNest(
      long outerCoefficient = 1,
      long innerCoefficient = 64,
      bool aliasSourceAndDestination = false,
      bool addOuterExitUse = false,
      bool addInnerExitCarrier = false,
      int outerTrips = 32,
      int innerTrips = 32,
      int sourceOffset = 0,
      bool wideAccess = false,
      bool splitBody = false,
      bool addInnerCarriedPhi = false,
      IrBinaryOp? reductionOp = null,
      bool observeIntermediate = false,
      bool lastValue = false,
      bool imperfect = false,
      bool varyingPreheader = false) {
    var sink = new IrArgument(IrType.Ptr, 0, "sink");
    var fn = new IrFunction("f", IrType.Void, [sink]);
    var entry = fn.CreateBlock("entry");
    var outerHeader = fn.CreateBlock("outer.head");
    var innerPreheader = fn.CreateBlock("inner.pre");
    var innerHeader = fn.CreateBlock("inner.head");
    var innerBody = fn.CreateBlock("inner.body");
    var innerLatch = splitBody ? fn.CreateBlock("inner.second") : innerBody;
    var outerLatch = fn.CreateBlock("outer.latch");
    var exit = fn.CreateBlock("exit");

    var source = entry.Append(new IrAlloca(IrType.I8) { Count = 4096 });
    var destination = aliasSourceAndDestination
      ? source
      : entry.Append(new IrAlloca(IrType.I8) { Count = 4096 });
    entry.Append(new IrBr(outerHeader));

    var i = outerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    var outerTest = outerHeader.Append(new IrCmp(IrCmpPred.Slt, i, new IrConstantInt(IrType.I16, outerTrips)));
    outerHeader.Append(new IrCondBr(outerTest, innerPreheader, exit));
    IrValue? preheaderValue = imperfect ? innerPreheader.Append(new IrBinary(IrBinaryOp.Add,
      varyingPreheader ? i : new IrConstantInt(IrType.I16, 1), new IrConstantInt(IrType.I16, 1))) : null;
    innerPreheader.Append(new IrBr(innerHeader));

    var j = innerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "j" });
    var innerTest = innerHeader.Append(new IrCmp(IrCmpPred.Slt, j, new IrConstantInt(IrType.I16, innerTrips)));
    innerHeader.Append(new IrCondBr(innerTest, innerBody, outerLatch));

    var body = new IrBuilder(innerBody);
    var index = AffineIndex(body, i, j, outerCoefficient, innerCoefficient);
    if (preheaderValue is not null)
      index = body.Add(index, preheaderValue);
    var sourceIndex = sourceOffset == 0 ? index : body.Add(index, new IrConstantInt(IrType.I16, sourceOffset));
    var loaded = body.Load(wideAccess ? IrType.I16 : IrType.I8, body.Gep(source, sourceIndex));
    if (splitBody) {
      body.Br(innerLatch);
      body = new IrBuilder(innerLatch);
    }
    var store = body.Store(loaded, body.Gep(destination, index));
    IrPhi? accumulator = null;
    if (reductionOp is not null || lastValue) {
      accumulator = outerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "sum.outer" });
      var innerAccumulator = innerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "sum.inner" });
      var update = lastValue ? body.Add(i, j) : innerLatch.Append(new IrBinary(reductionOp!.Value, innerAccumulator, i));
      accumulator.AddIncoming(new IrConstantInt(IrType.I16, reductionOp == IrBinaryOp.Mul ? 1 : 0), entry);
      accumulator.AddIncoming(innerAccumulator, outerLatch);
      innerAccumulator.AddIncoming(accumulator, innerPreheader);
      innerAccumulator.AddIncoming(update, innerLatch);
      if (observeIntermediate)
        body.Store(update, sink);
    }
    var nextJ = body.Add(j, new IrConstantInt(IrType.I16, 1));
    body.Br(innerHeader);

    var outerBuilder = new IrBuilder(outerLatch);
    var nextI = outerBuilder.Add(i, new IrConstantInt(IrType.I16, 1));
    outerBuilder.Br(outerHeader);

    i.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    i.AddIncoming(nextI, outerLatch);
    j.AddIncoming(new IrConstantInt(IrType.I16, 0), innerPreheader);
    j.AddIncoming(nextJ, innerLatch);
    if (addInnerCarriedPhi) {
      var carried = innerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "carried" });
      carried.AddIncoming(new IrConstantInt(IrType.I16, 0), innerPreheader);
      carried.AddIncoming(i, innerLatch);
    }

    var exitBuilder = new IrBuilder(exit);
    if (accumulator is not null)
      exitBuilder.Store(accumulator, sink);
    if (addOuterExitUse)
      exitBuilder.Store(i, sink);
    if (addInnerExitCarrier) {
      var carrier = outerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "j.exit" });
      carrier.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
      carrier.AddIncoming(j, outerLatch);
      exitBuilder.Store(carrier, sink);
    }
    exitBuilder.Ret();

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return new(fn, outerHeader, innerHeader, exit, i, j, store);
  }

  private static IrValue AffineIndex(IrBuilder builder, IrValue outer, IrValue inner, long outerCoefficient, long innerCoefficient) {
    IrValue? result = null;
    AddTerm(outer, outerCoefficient);
    AddTerm(inner, innerCoefficient);
    return result ?? new IrConstantInt(IrType.I16, 0);

    void AddTerm(IrValue value, long coefficient) {
      if (coefficient == 0)
        return;
      IrValue term = coefficient == 1
        ? value
        : builder.Mul(value, new IrConstantInt(IrType.I16, coefficient));
      result = result is null ? term : builder.Add(result, term);
    }
  }

  [Test]
  public void Nest_GivenOuterCounterHasSmallerMemoryStride_ThenCountersAreInterchanged() {
    var fixture = CreateNest();

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);

    Assert.That(fixture.OuterCounter.Parent, Is.Null);
    Assert.That(fixture.InnerCounter.Parent, Is.Null);
    Assert.That(fixture.OuterHeader.Phis.Single().Name, Is.EqualTo("j"));
    Assert.That(fixture.InnerHeader.Phis.Single().Name, Is.EqualTo("i"));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void RunAnalyzed_GivenCachedLoopAndScalarFacts_ThenOnlyChangedSsaFactsAreInvalidated(bool profitable) {
    var fixture = CreateNest(outerCoefficient: profitable ? 1 : 64, innerCoefficient: profitable ? 64 : 1);
    IrLoopAnalysis? loops = null;
    IrScalarEvolution? scalarEvolution = null;
    var manager = new IrPassManager { VerifyEachPass = true }
      .AddAnalyzed("before", (_, analyses) => {
        loops = analyses.Get(IrAnalyses.Loops);
        scalarEvolution = analyses.Get(IrAnalyses.ScalarEvolution);
        return IrPassResult.Unchanged;
      })
      .AddAnalyzed("interchange", (fn, analyses) => LoopInterchange.RunAnalyzed(fn, analyses))
      .AddAnalyzed("after", (_, analyses) => {
        Assert.That(analyses.Get(IrAnalyses.Loops), Is.SameAs(loops));
        if (profitable) {
          Assert.That(analyses.IsCached(IrAnalyses.ScalarEvolution), Is.False);
          Assert.That(analyses.Get(IrAnalyses.ScalarEvolution), Is.Not.SameAs(scalarEvolution));
        } else
          Assert.That(analyses.Get(IrAnalyses.ScalarEvolution), Is.SameAs(scalarEvolution));
        return IrPassResult.Unchanged;
      });

    Assert.That(manager.Run(fixture.Fn), Is.EqualTo(profitable ? 1 : 0));
  }

  [Test]
  public void Nest_GivenTwoBodyBlocks_ThenInterchangePreservesTheCfg() {
    var fixture = CreateNest(splitBody: true);
    var blocks = fixture.Fn.Blocks.ToArray();

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(fixture.Fn.Blocks, Is.EqualTo(blocks));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Nest_GivenUnmodeledInnerHeaderPhi_ThenInterchangeDeclines() {
    var fixture = CreateNest(addInnerCarriedPhi: true);

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [TestCase(IrBinaryOp.Add, false, 1)]
  [TestCase(IrBinaryOp.Mul, false, 1)]
  [TestCase(IrBinaryOp.Sub, false, 0)]
  [TestCase(IrBinaryOp.Add, true, 0)]
  public void Nest_GivenReduction_ThenOnlyClosedAssociativeRecurrencesInterchange(
      IrBinaryOp op, bool observeIntermediate, int expected) {
    var fixture = CreateNest(reductionOp: op, observeIntermediate: observeIntermediate);
    var accumulator = fixture.OuterHeader.Phis.Single(phi => phi.Name == "sum.outer");
    var result = fixture.Exit.Instructions.OfType<IrStore>().Single();

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(expected));
    Assert.That(result.Value, Is.SameAs(accumulator));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Nest_GivenLastValueCarrier_ThenTheFinalTupleRemainsObservable() {
    var fixture = CreateNest(lastValue: true);
    var accumulator = fixture.OuterHeader.Phis.Single(phi => phi.Name == "sum.outer");
    var result = fixture.Exit.Instructions.OfType<IrStore>().Single();

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(result.Value, Is.SameAs(accumulator));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Nest_GivenBothStridesConsumeACacheLine_ThenTargetCostDeclinesTheSwap() {
    var targetless = CreateNest(outerCoefficient: 64, innerCoefficient: 128, outerTrips: 2, innerTrips: 2);
    var cached = CreateNest(outerCoefficient: 64, innerCoefficient: 128, outerTrips: 2, innerTrips: 2);
    var target = new TargetCost(CpuTier.P6, CostObjective.Speed);

    Assert.That(LoopInterchange.Run(targetless.Fn), Is.EqualTo(1));
    Assert.That(LoopInterchange.Run(cached.Fn, target), Is.Zero);
    Assert.That(IrVerifier.Verify(cached.Fn), Is.Empty);
  }

  [Test]
  public void TargetCost_GivenPackedWidth_ThenContiguousAccessGetsTheLaneDiscount() {
    var target = new TargetCost(CpuTier.P6, CostObjective.Speed);
    Assert.That(target.LoopAccessCost(2, 2, 16), Is.LessThan(target.LoopAccessCost(2, 2, 0)));
    Assert.That(target.LoopAccessCost(4, 2, 16), Is.EqualTo(target.LoopAccessCost(4, 2, 0)));
  }

  [TestCase(false, 1)]
  [TestCase(true, 0)]
  public void Nest_GivenImperfectPreheader_ThenOnlyInvariantWorkCanSurvive(bool varying, int expected) {
    var fixture = CreateNest(imperfect: true, varyingPreheader: varying);

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Nest_GivenThreeDimensions_ThenAdjacentSwapsMoveTheContiguousCounterInnermost() {
    var (fn, headers) = CreateTripleNest();
    var changes = 0;
    for (var pass = 0; pass < 3; ++pass) {
      changes += LoopInterchange.Run(fn);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    }

    Assert.That(changes, Is.EqualTo(3));
    Assert.That(headers.Select(header => header.Phis.Single().Name), Is.EqualTo(new[] { "k", "j", "i" }));
    Assert.That(LoopInterchange.Run(fn), Is.Zero);
  }

  [Test]
  public void Nest_GivenThreeDimensionsWithReversingDependence_ThenItsOrderIsRetained() {
    var (fn, headers) = CreateTripleNest(sourceOffset: 7);
    LoopInterchange.Run(fn);

    Assert.That(headers[0].Phis.Single().Name, Is.EqualTo("i"));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static (IrFunction Fn, IrBasicBlock[] Headers) CreateTripleNest(int sourceOffset = 0) {
    var fn = new IrFunction("triple", IrType.Void, []);
    var entry = fn.CreateBlock("entry");
    var headers = new IrBasicBlock[3];
    var preheaders = new IrBasicBlock[3];
    var latches = new IrBasicBlock[3];
    var counters = new IrPhi[3];
    preheaders[0] = entry;
    for (var axis = 0; axis < 3; ++axis) {
      headers[axis] = fn.CreateBlock("head" + axis);
      if (axis < 2)
        preheaders[axis + 1] = fn.CreateBlock("pre" + (axis + 1));
      latches[axis] = fn.CreateBlock("latch" + axis);
      counters[axis] = headers[axis].AppendPhi(new IrPhi(IrType.I16) { Name = new[] { "i", "j", "k" }[axis] });
    }
    var exit = fn.CreateBlock("exit");
    var storage = entry.Append(new IrAlloca(IrType.I8) { Count = 512 });
    for (var axis = 0; axis < 3; ++axis) {
      preheaders[axis].Append(new IrBr(headers[axis]));
      var test = headers[axis].Append(new IrCmp(IrCmpPred.Slt, counters[axis], new IrConstantInt(IrType.I16, 4)));
      headers[axis].Append(new IrCondBr(test, axis == 2 ? latches[axis] : preheaders[axis + 1],
        axis == 0 ? exit : latches[axis - 1]));
    }

    var body = new IrBuilder(latches[2]);
    var index = body.Add(AffineIndex(body, counters[0], counters[1], 1, 8),
      body.Mul(counters[2], new IrConstantInt(IrType.I16, 64)));
    var source = sourceOffset == 0 ? index : body.Add(index, new IrConstantInt(IrType.I16, sourceOffset));
    body.Store(body.Load(IrType.I8, body.Gep(storage, source)), body.Gep(storage, index));
    for (var axis = 0; axis < 3; ++axis) {
      var latch = new IrBuilder(latches[axis]);
      var next = latch.Add(counters[axis], new IrConstantInt(IrType.I16, 1));
      latch.Br(headers[axis]);
      counters[axis].AddIncoming(new IrConstantInt(IrType.I16, 0), preheaders[axis]);
      counters[axis].AddIncoming(next, latches[axis]);
    }
    new IrBuilder(exit).Ret();

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return (fn, headers);
  }

  [Test]
  public void Nest_GivenCurrentInnerStrideIsAlreadySmaller_ThenItIsLeftAlone() {
    var fixture = CreateNest(outerCoefficient: 64, innerCoefficient: 1);

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.That(fixture.OuterCounter.Parent, Is.SameAs(fixture.OuterHeader));
  }

  [Test]
  public void Nest_GivenReadAndWriteAliasOnlyWithinAnIteration_ThenInterchangeIsLegal() {
    var fixture = CreateNest(aliasSourceAndDestination: true);

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.That(LoopInterchange.Run(fixture.Fn), Is.Zero, "must not swap back");
  }

  [TestCase(1, false, 1, 1)]
  [TestCase(64, false, 1, 1)]
  [TestCase(63, false, 1, 0)]
  [TestCase(62, true, 2, 0)]
  [TestCase(63, true, 2, 0)]
  [TestCase(64, true, 2, 1)]
  public void Nest_GivenSameRootDependences_ThenOnlyReversingDirectionsBlockInterchange(
      int sourceOffset, bool wideAccess, int outerCoefficient, int expected) {
    var fixture = CreateNest(aliasSourceAndDestination: true, sourceOffset: sourceOffset,
      wideAccess: wideAccess, outerCoefficient: outerCoefficient);

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Nest_GivenWriteDoesNotVaryWithOuterLoop_ThenSelfDependencePreservesOrder() {
    var sink = new IrArgument(IrType.Ptr, 0, "sink");
    var fn = new IrFunction("f", IrType.Void, [sink]);
    var entry = fn.CreateBlock("entry");
    var outerHeader = fn.CreateBlock("outer.head");
    var innerPreheader = fn.CreateBlock("inner.pre");
    var innerHeader = fn.CreateBlock("inner.head");
    var innerBody = fn.CreateBlock("inner.body");
    var outerLatch = fn.CreateBlock("outer.latch");
    var exit = fn.CreateBlock("exit");
    var destination = entry.Append(new IrAlloca(IrType.I8) { Count = 64 });
    entry.Append(new IrBr(outerHeader));
    var i = outerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    var outerTest = outerHeader.Append(new IrCmp(IrCmpPred.Slt, i, new IrConstantInt(IrType.I16, 32)));
    outerHeader.Append(new IrCondBr(outerTest, innerPreheader, exit));
    innerPreheader.Append(new IrBr(innerHeader));
    var j = innerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "j" });
    var innerTest = innerHeader.Append(new IrCmp(IrCmpPred.Slt, j, new IrConstantInt(IrType.I16, 32)));
    innerHeader.Append(new IrCondBr(innerTest, innerBody, outerLatch));
    var body = new IrBuilder(innerBody);
    body.Store(new IrConstantInt(IrType.I8, 7), body.Gep(destination, j));
    var nextJ = body.Add(j, new IrConstantInt(IrType.I16, 1));
    body.Br(innerHeader);
    var latch = new IrBuilder(outerLatch);
    var nextI = latch.Add(i, new IrConstantInt(IrType.I16, 1));
    latch.Br(outerHeader);
    i.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    i.AddIncoming(nextI, outerLatch);
    j.AddIncoming(new IrConstantInt(IrType.I16, 0), innerPreheader);
    j.AddIncoming(nextJ, innerBody);
    new IrBuilder(exit).Ret();

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(LoopInterchange.Run(fn), Is.EqualTo(1), "writes to each j-address retain their relative i-order");
  }

  [Test]
  public void Nest_GivenOuterCounterIsReadAfterLoop_ThenItsFinalValueIsPreserved() {
    var fixture = CreateNest(addOuterExitUse: true);
    var exitStore = fixture.Exit.Instructions.OfType<IrStore>().Single();

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.That(exitStore.Value, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrConstantInt)exitStore.Value).Value, Is.EqualTo(32));
  }

  [Test]
  public void Nest_GivenInnerCounterHasOuterExitCarrier_ThenItsFinalValueIsPreserved() {
    var fixture = CreateNest(addInnerExitCarrier: true);
    var exitStore = fixture.Exit.Instructions.OfType<IrStore>().Single();

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.That(exitStore.Value, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrConstantInt)exitStore.Value).Value, Is.EqualTo(32));
    Assert.That(fixture.OuterHeader.Phis.Select(phi => phi.Name), Is.EqualTo(new[] { "j" }));
  }

  [Test]
  public void Nest_GivenAffineIndexCanWrap_ThenItIsLeftAlone() {
    var fixture = CreateNest(outerCoefficient: 1, innerCoefficient: 2000);

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }
}
