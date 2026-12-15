using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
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
      bool transpose = false,
      int storageCount = storageCount,
      int outerStart = 0, int innerStart = 0,
      int outerStep = 1, int innerStep = 1) {
    var sink = new IrArgument(IrType.Ptr, 0, "sink");
    var fn = new IrFunction("f", IrType.Void, [sink]);
    var entry = fn.CreateBlock("entry");
    var outerHeader = fn.CreateBlock("outer.head");
    var innerPreheader = fn.CreateBlock("inner.pre");
    var innerHeader = fn.CreateBlock("inner.head");
    var innerBody = fn.CreateBlock("inner.body");
    var outerLatch = fn.CreateBlock("outer.latch");
    var exit = fn.CreateBlock("exit");

    var source = entry.Append(new IrAlloca(IrType.I8) { Count = storageCount });
    var destination = aliasSourceAndDestination
      ? source
      : entry.Append(new IrAlloca(IrType.I8) { Count = storageCount });
    entry.Append(new IrBr(outerHeader));

    var i = outerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    var outerTest = outerHeader.Append(new IrCmp(outerStep > 0 ? IrCmpPred.Slt : IrCmpPred.Sgt,
      i, new IrConstantInt(IrType.I16, outerStart + outerTrips * outerStep)));
    outerHeader.Append(new IrCondBr(outerTest, innerPreheader, exit));
    innerPreheader.Append(new IrBr(innerHeader));

    var j = innerHeader.AppendPhi(new IrPhi(IrType.I16) { Name = "j" });
    var innerTest = innerHeader.Append(new IrCmp(innerStep > 0 ? IrCmpPred.Slt : IrCmpPred.Sgt,
      j, new IrConstantInt(IrType.I16, innerStart + innerTrips * innerStep)));
    innerHeader.Append(new IrCondBr(innerTest, innerBody, outerLatch));

    var body = new IrBuilder(innerBody);
    var index = AffineIndex(body, i, j, outerCoefficient, innerCoefficient);
    var loaded = body.Load(IrType.I8, body.Gep(source, index));
    var destinationIndex = transpose ? AffineIndex(body, i, j, innerCoefficient, outerCoefficient) : index;
    var store = body.Store(loaded, body.Gep(destination, destinationIndex));
    var nextJ = body.Add(j, new IrConstantInt(IrType.I16, innerStep));
    body.Br(innerHeader);

    var outerBuilder = new IrBuilder(outerLatch);
    var nextI = outerBuilder.Add(i, new IrConstantInt(IrType.I16, outerStep));
    outerBuilder.Br(outerHeader);

    i.AddIncoming(new IrConstantInt(IrType.I16, outerStart), entry);
    i.AddIncoming(nextI, outerLatch);
    j.AddIncoming(new IrConstantInt(IrType.I16, innerStart), innerPreheader);
    j.AddIncoming(nextJ, innerBody);

    var exitBuilder = new IrBuilder(exit);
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

  [Test]
  public void Nest_GivenCurrentInnerStrideIsAlreadySmaller_ThenItIsLeftAlone() {
    var fixture = CreateNest(outerCoefficient: 64, innerCoefficient: 1);

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.That(fixture.OuterCounter.Parent, Is.SameAs(fixture.OuterHeader));
  }

  [Test]
  public void Nest_GivenReadAndWriteMayAliasAtDifferentSites_ThenLegalityDeclines() {
    var fixture = CreateNest(aliasSourceAndDestination: true);

    Assert.That(LoopInterchange.Run(fixture.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Nest_GivenWriteDoesNotVaryWithOuterLoop_ThenSelfDependenceDeclines() {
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
    Assert.That(LoopInterchange.Run(fn), Is.Zero, "every outer iteration writes the same j-addresses");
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

  [TestCase(64, 64)]
  [TestCase(35, 37)]
  public void Tiling_GivenIndependentTranspose_ThenEveryPointAndFinalCounterIsPreserved(int rows, int columns) {
    var fixture = CreateNest(transpose: true, outerTrips: rows, innerTrips: columns,
      addOuterExitUse: true, addInnerExitCarrier: true);
    var cost = new TargetCost(CpuTier.I80486, CostObjective.Speed);
    var expected = VisitPoints(fixture);

    Assert.That(LoopTiling.Run(fixture.Fn, cost), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    var actual = VisitPoints(fixture);
    Assert.Multiple(() => {
      Assert.That(actual, Is.EquivalentTo(expected), "each original point exactly once");
      Assert.That(actual, Is.Not.EqualTo(expected), "the traversal must actually change");
      Assert.That(fixture.Exit.Instructions.OfType<IrStore>().Select(s => ((IrConstantInt)s.Value).Value),
        Is.EqualTo(new long[] { rows, columns }));
      Assert.That(LoopTiling.Run(fixture.Fn, cost), Is.Zero);
    });
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed)]
  [TestCase(CpuTier.I80286, CostObjective.Speed)]
  [TestCase(CpuTier.I80386, CostObjective.Speed)]
  [TestCase(CpuTier.I80486, CostObjective.Size)]
  [TestCase(CpuTier.Pentium, CostObjective.Balanced)]
  public void Tiling_GivenUnsuitableTarget_ThenNestIsUnchanged(CpuTier tier, CostObjective objective) {
    var fixture = CreateNest(transpose: true, outerTrips: 35, innerTrips: 37);
    Assert.That(LoopTiling.Run(fixture.Fn, new TargetCost(tier, objective)), Is.Zero);
    Assert.That(fixture.Fn.Blocks, Has.Count.EqualTo(7));
  }

  [TestCase(true, true, 35, 37)]
  [TestCase(false, false, 35, 37)]
  [TestCase(false, true, 16, 37)]
  public void Tiling_GivenAliasOrNoLocalityBenefit_ThenNestIsUnchanged(
      bool aliases, bool transpose, int rows, int columns) {
    var fixture = CreateNest(aliasSourceAndDestination: aliases, transpose: transpose,
      outerTrips: rows, innerTrips: columns);
    Assert.That(LoopTiling.Run(fixture.Fn, new TargetCost(CpuTier.I80486, CostObjective.Speed)), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Tiling_GivenDescendingAndNonUnitSteps_ThenPartialTilesPreserveAllPoints() {
    var fixture = CreateNest(transpose: true, outerTrips: 35, innerTrips: 37, storageCount: 8192,
      outerStart: 70, outerStep: -2, innerStart: 1, innerStep: 2,
      addOuterExitUse: true, addInnerExitCarrier: true);
    var expected = VisitPoints(fixture);
    Assert.That(LoopTiling.Run(fixture.Fn, new TargetCost(CpuTier.I80486, CostObjective.Speed)), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
      Assert.That(VisitPoints(fixture), Is.EquivalentTo(expected));
      Assert.That(fixture.Exit.Instructions.OfType<IrStore>().Select(s => ((IrConstantInt)s.Value).Value),
        Is.EqualTo(new long[] { 0, 75 }));
    });
  }

  [Test]
  public void Tiling_GivenAnAffineAccessOutsideItsObject_ThenDeclines() {
    var fixture = CreateNest(transpose: true, outerTrips: 35, innerTrips: 37, storageCount: 1024);
    Assert.That(LoopTiling.Run(fixture.Fn, new TargetCost(CpuTier.I80486, CostObjective.Speed)), Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Tiling_GivenTargetAwarePipeline_ThenRunsBeforeInductionSimplification() {
    var cost = new TargetCost(CpuTier.I80486, CostObjective.Speed);
    var plan = IrMiddleEndPipeline.Standard(optimizeForSpeed: true, targetCost: cost).PassPlan
      .Select(pass => pass.Name).ToList();
    Assert.Multiple(() => {
      Assert.That(plan, Does.Contain("tiling"));
      Assert.That(plan.IndexOf("tiling"), Is.LessThan(plan.IndexOf("ivsimplify")));
      Assert.That(IrMiddleEndPipeline.Standard(optimizeForSpeed: true).PassPlan.Select(pass => pass.Name),
        Does.Not.Contain("tiling"));
      Assert.That(IrMiddleEndPipeline.Legalize().PassPlan.Select(pass => pass.Name), Does.Not.Contain("tiling"));
    });
  }

  // Execute just the integer control of this fixture, recording every visit to its original store.
  // This checks the actual transformed CFG (including phi edges and partial tiles), not a second
  // implementation of the tiling formula.
  private static List<(long Row, long Column)> VisitPoints(Fixture fixture) {
    var values = new Dictionary<IrValue, long>();
    var points = new List<(long, long)>();
    var block = fixture.Fn.Entry!;
    IrBasicBlock? previous = null;
    long Value(IrValue value) => value is IrConstantInt constant ? constant.Value : values[value];

    for (var visits = 0; visits < 100000; ++visits) {
      if (ReferenceEquals(block, fixture.Exit))
        return points;
      var incoming = block.Phis.Select(phi => (Phi: phi, Value: Value(phi.IncomingFrom(previous!)!))).ToArray();
      foreach (var item in incoming)
        values[item.Phi] = item.Value;
      foreach (var instruction in block.Instructions) {
        switch (instruction) {
          case IrBinary { Op: IrBinaryOp.Add } add:
            values[add] = Value(add.Lhs) + Value(add.Rhs);
            break;
          case IrBinary { Op: IrBinaryOp.Mul } mul:
            values[mul] = Value(mul.Lhs) * Value(mul.Rhs);
            break;
          case IrCmp cmp:
            values[cmp] = (cmp.Pred switch {
              IrCmpPred.Slt => Value(cmp.Lhs) < Value(cmp.Rhs),
              IrCmpPred.Sle => Value(cmp.Lhs) <= Value(cmp.Rhs),
              IrCmpPred.Sgt => Value(cmp.Lhs) > Value(cmp.Rhs),
              IrCmpPred.Sge => Value(cmp.Lhs) >= Value(cmp.Rhs),
              _ => throw new InvalidOperationException("unexpected comparison"),
            }) ? 1 : 0;
            break;
          case IrSelect select:
            values[select] = Value(select.Condition) != 0 ? Value(select.IfTrue) : Value(select.IfFalse);
            break;
          case IrStore store when ReferenceEquals(store, fixture.BodyStore):
            points.Add((Value(fixture.OuterCounter), Value(fixture.InnerCounter)));
            break;
        }
      }
      var next = block.Terminator switch {
        IrBr br => br.Target,
        IrCondBr br => Value(br.Condition) != 0 ? br.IfTrue : br.IfFalse,
        _ => throw new InvalidOperationException("unexpected terminator"),
      };
      previous = block;
      block = next;
    }
    throw new InvalidOperationException("loop did not terminate");
  }
}
