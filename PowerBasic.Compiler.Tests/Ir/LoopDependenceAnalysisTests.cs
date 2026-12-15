using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopDependenceAnalysisTests {

  private static IrLoopDependenceInfo AnalyzeLoop(
      Action<IrBuilder, IrPhi, IrAlloca, IrAlloca> emit,
      long start = 0,
      long limit = 8,
      long step = 1) {
    var fn = new IrFunction("f", IrType.Void);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");

    var first = entry.Append(new IrAlloca(IrType.I8) { Count = 256 });
    var second = entry.Append(new IrAlloca(IrType.I8) { Count = 256 });
    entry.Append(new IrBr(head));

    var counter = head.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    var predicate = step > 0 ? IrCmpPred.Slt : IrCmpPred.Sgt;
    var test = head.Append(new IrCmp(predicate, counter, new IrConstantInt(IrType.I16, limit)));
    head.Append(new IrCondBr(test, body, exit));

    var builder = new IrBuilder(body);
    emit(builder, counter, first, second);
    var next = builder.Add(counter, new IrConstantInt(IrType.I16, step));
    builder.Br(head);
    new IrBuilder(exit).Ret();

    counter.AddIncoming(new IrConstantInt(IrType.I16, start), entry);
    counter.AddIncoming(next, body);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return IrLoopDependenceAnalysis.Analyze(fn, head)!;
  }

  private static IrValue Address(IrBuilder builder, IrValue storage, IrPhi counter, long scale = 1, long offset = 0) {
    IrValue index = counter;
    if (scale != 1)
      index = builder.Mul(index, new IrConstantInt(IrType.I16, scale));
    if (offset != 0)
      index = builder.Add(index, new IrConstantInt(IrType.I16, offset));
    return builder.Gep(storage, index);
  }

  [Test]
  public void DistinctArrays_AreProvenIndependent() {
    var info = AnalyzeLoop((builder, i, first, second) => {
      builder.Store(new IrConstantInt(IrType.I8, 1), Address(builder, first, i));
      builder.Load(IrType.I8, Address(builder, second, i));
    });

    Assert.That(info.IsComplete, Is.True);
    Assert.That(info.Dependences, Is.Empty);
    Assert.That(info.HasLoopCarriedDependence, Is.False);
  }

  [Test]
  public void PreviousElementRead_IsDistanceOneFlowDependence() {
    IrLoad? load = null;
    IrStore? store = null;
    var info = AnalyzeLoop((builder, i, first, _) => {
      load = builder.Load(IrType.I8, Address(builder, first, i, offset: -1));
      store = builder.Store(new IrConstantInt(IrType.I8, 1), Address(builder, first, i));
    }, start: 1, limit: 8);

    Assert.That(info.IsComplete, Is.True);
    var dependence = info.Dependences.Single();
    Assert.That(dependence.Kind, Is.EqualTo(IrDependenceKind.Flow));
    Assert.That(dependence.Direction, Is.EqualTo(IrDependenceDirection.Less));
    Assert.That(dependence.Distance, Is.EqualTo(1));
    Assert.That(dependence.Source.Instruction, Is.SameAs(store));
    Assert.That(dependence.Sink.Instruction, Is.SameAs(load));
  }

  [Test]
  public void NextElementRead_IsDistanceOneAntiDependence() {
    IrLoad? load = null;
    IrStore? store = null;
    var info = AnalyzeLoop((builder, i, first, _) => {
      load = builder.Load(IrType.I8, Address(builder, first, i, offset: 1));
      store = builder.Store(new IrConstantInt(IrType.I8, 1), Address(builder, first, i));
    }, limit: 7);

    Assert.That(info.IsComplete, Is.True);
    var dependence = info.Dependences.Single();
    Assert.That(dependence.Kind, Is.EqualTo(IrDependenceKind.Anti));
    Assert.That(dependence.Direction, Is.EqualTo(IrDependenceDirection.Less));
    Assert.That(dependence.Distance, Is.EqualTo(1));
    Assert.That(dependence.Source.Instruction, Is.SameAs(load));
    Assert.That(dependence.Sink.Instruction, Is.SameAs(store));
  }

  [Test]
  public void SameElementReadThenWrite_IsOnlyEqualDirection() {
    var info = AnalyzeLoop((builder, i, first, _) => {
      builder.Load(IrType.I8, Address(builder, first, i));
      builder.Store(new IrConstantInt(IrType.I8, 1), Address(builder, first, i));
    });

    Assert.That(info.IsComplete, Is.True);
    var dependence = info.Dependences.Single();
    Assert.That(dependence.Kind, Is.EqualTo(IrDependenceKind.Anti));
    Assert.That(dependence.Direction, Is.EqualTo(IrDependenceDirection.Equal));
    Assert.That(dependence.Distance, Is.Zero);
    Assert.That(info.HasLoopCarriedDependence, Is.False);
  }

  [Test]
  public void ByteStrideWordStore_SelfOverlapsNextIteration() {
    var info = AnalyzeLoop((builder, i, first, _) => {
      builder.Store(new IrConstantInt(IrType.I16, 0x1234), Address(builder, first, i));
    });

    Assert.That(info.IsComplete, Is.True);
    var dependence = info.Dependences.Single();
    Assert.That(dependence.Kind, Is.EqualTo(IrDependenceKind.Output));
    Assert.That(dependence.Direction, Is.EqualTo(IrDependenceDirection.Less));
    Assert.That(dependence.Distance, Is.EqualTo(1));
  }

  [Test]
  public void InvariantStore_HasLoopCarriedOutputDependence() {
    var info = AnalyzeLoop((builder, _, first, _) =>
      builder.Store(new IrConstantInt(IrType.I8, 1), first));

    Assert.That(info.IsComplete, Is.True);
    Assert.That(info.HasLoopCarriedDependence, Is.True);
    Assert.That(info.Dependences.Any(d => d.Kind == IrDependenceKind.Output && d.Distance == 1), Is.True);
  }

  [Test]
  public void UnequalStrides_WhenGcdCannotDivideOffset_AreProvenIndependent() {
    var info = AnalyzeLoop((builder, i, first, _) => {
      builder.Store(new IrConstantInt(IrType.I8, 1), Address(builder, first, i, scale: 4));
      builder.Load(IrType.I8, Address(builder, first, i, scale: 6, offset: 1));
    });

    Assert.That(info.IsComplete, Is.True);
    Assert.That(info.Dependences, Is.Empty);
  }

  [TestCase(4, 6, 2, 8, 1)]
  [TestCase(4, 6, 2, 2, 1)]
  [TestCase(4, 6, 10, 3, 1)]
  [TestCase(0, 3, -6, 8, 1)]
  [TestCase(-2, 3, -4, 8, 1)]
  [TestCase(2, 3, 1, 8, 2)]
  [TestCase(2, -3, 4, 8, 1)]
  public void UnequalStrides_GivenBoundedDomain_MatchByteOverlapOracle(
      int a, int b, int offset, int trips, int width) {
    IrStore? store = null;
    IrLoad? load = null;
    var info = AnalyzeLoop((builder, i, first, _) => {
      store = builder.Store(new IrConstantInt(width == 1 ? IrType.I8 : IrType.I16, 1),
        Address(builder, first, i, scale: a, offset: 64));
      load = builder.Load(IrType.I8, Address(builder, first, i, scale: b, offset: 64 + offset));
    }, limit: trips);

    var expected = new HashSet<(IrDependenceKind, long)>();
    for (var i = 0; i < trips; ++i)
      for (var j = 0; j < trips; ++j) {
        var x = a * i;
        var y = b * j + offset;
        if (x <= y && y < x + width)
          expected.Add((i <= j ? IrDependenceKind.Flow : IrDependenceKind.Anti, Math.Abs(i - j)));
      }
    var actual = info.Dependences.Where(d =>
      (ReferenceEquals(d.Source.Instruction, store) && ReferenceEquals(d.Sink.Instruction, load))
      || (ReferenceEquals(d.Source.Instruction, load) && ReferenceEquals(d.Sink.Instruction, store)))
      .Select(d => (d.Kind, d.Distance));
    Assert.That(info.IsComplete, Is.True);
    Assert.That(actual, Is.EquivalentTo(expected));
  }

  [TestCase(8, 1, false)]
  [TestCase(1, 1, true)]
  public void RectangularNest_GivenAffineStore_ReportsLexicographicDirections(
      int outerStride, int innerStride, bool overlaps) {
    var fn = new IrFunction("nest", IrType.Void);
    var entry = fn.CreateBlock("entry");
    var outer = fn.CreateBlock("outer");
    var pre = fn.CreateBlock("inner.pre");
    var inner = fn.CreateBlock("inner");
    var body = fn.CreateBlock("body");
    var latch = fn.CreateBlock("outer.latch");
    var exit = fn.CreateBlock("exit");
    var storage = entry.Append(new IrAlloca(IrType.I8) { Count = 64 });
    entry.Append(new IrBr(outer));

    var i = outer.AppendPhi(new IrPhi(IrType.I16));
    var outerTest = outer.Append(new IrCmp(IrCmpPred.Slt, i, new IrConstantInt(IrType.I16, 3)));
    outer.Append(new IrCondBr(outerTest, pre, exit));
    pre.Append(new IrBr(inner));
    var j = inner.AppendPhi(new IrPhi(IrType.I16));
    var innerTest = inner.Append(new IrCmp(IrCmpPred.Slt, j, new IrConstantInt(IrType.I16, 4)));
    inner.Append(new IrCondBr(innerTest, body, latch));
    var builder = new IrBuilder(body);
    var x = builder.Mul(i, new IrConstantInt(IrType.I16, outerStride));
    var y = builder.Mul(j, new IrConstantInt(IrType.I16, innerStride));
    builder.Store(new IrConstantInt(IrType.I8, 1), builder.Gep(storage, builder.Add(x, y)));
    var nextJ = builder.Add(j, new IrConstantInt(IrType.I16, 1));
    builder.Br(inner);
    var outerBuilder = new IrBuilder(latch);
    var nextI = outerBuilder.Add(i, new IrConstantInt(IrType.I16, 1));
    outerBuilder.Br(outer);
    i.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    i.AddIncoming(nextI, latch);
    j.AddIncoming(new IrConstantInt(IrType.I16, 0), pre);
    j.AddIncoming(nextJ, body);
    new IrBuilder(exit).Ret();

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var info = IrLoopDependenceAnalysis.AnalyzeNest(fn, outer)!;
    Assert.That(info.IsComplete, Is.True);
    Assert.That(info.Headers, Is.EqualTo(new[] { outer, inner }));
    Assert.That(info.Dependences.Count, Is.EqualTo(overlaps ? 1 : 0));
    if (overlaps)
      Assert.That(info.Dependences.Single().Directions,
        Is.EqualTo(new[] { IrDependenceDirection.Less, IrDependenceDirection.Greater }));
  }

  [Test]
  public void DescendingCounter_UsesExecutionOrdinalRatherThanCounterOrder() {
    var info = AnalyzeLoop((builder, i, first, _) => {
      builder.Load(IrType.I8, Address(builder, first, i, offset: 1));
      builder.Store(new IrConstantInt(IrType.I8, 1), Address(builder, first, i));
    }, start: 7, limit: 0, step: -1);

    Assert.That(info.IsComplete, Is.True);
    Assert.That(info.Dependences.Single().Kind, Is.EqualTo(IrDependenceKind.Flow));
    Assert.That(info.Dependences.Single().Distance, Is.EqualTo(1));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void MixedCoefficients_GivenSmallNest_MatchExhaustiveDirectionOracle(bool equalStrides) {
    long[] trips = [3, 2, 4];
    long[] first = [1, -4, 12];
    long[] second = equalStrides ? [1, -4, 12] : [2, 3, -8];
    var points = (from i in Enumerable.Range(0, 3)
                  from j in Enumerable.Range(0, 2)
                  from k in Enumerable.Range(0, 4)
                  select new long[] { i, j, k }).ToArray();
    foreach (var a in Enum.GetValues<IrDependenceDirection>())
      foreach (var b in Enum.GetValues<IrDependenceDirection>())
        foreach (var c in Enum.GetValues<IrDependenceDirection>())
          for (var offset = -5; offset <= 5; ++offset) {
            IrDependenceDirection[] directions = [a, b, c];
            var expected = points.Any(p => points.Any(q => {
              for (var axis = 0; axis < directions.Length; ++axis) {
                var direction = p[axis] < q[axis] ? IrDependenceDirection.Less
                  : p[axis] > q[axis] ? IrDependenceDirection.Greater : IrDependenceDirection.Equal;
                if (direction != directions[axis])
                  return false;
              }
              var x = first.Zip(p, (stride, i) => stride * i).Sum();
              var y = offset + second.Zip(q, (stride, i) => stride * i).Sum();
              return x < y + 3 && y < x + 2;
            }));
            Assert.That(IrAffineDependenceSolver.Test(first, second, 0, offset, 2, 3, trips, directions),
              Is.EqualTo(expected), $"vector {a}/{b}/{c}, offset {offset}");
          }
  }

  [Test]
  public void ExcessiveDistanceSet_RemainsUnknownRatherThanTruncating() {
    Assert.That(IrAffineDependenceSolver.FindDistances(1, 0, 0, 0, 1, 1, 100000), Is.Null);
  }

  [Test]
  public void WrappingAffineIndex_RemainsUnknownRatherThanUsingMathematicalValue() {
    var info = AnalyzeLoop((builder, i, first, _) => {
      var address = Address(builder, first, i, scale: 4000);
      builder.Store(new IrConstantInt(IrType.I8, 1), address);
      builder.Load(IrType.I8, address);
    }, limit: 10);

    Assert.That(info.IsComplete, Is.False);
  }
}