using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class IrReductionAnalysisTests {

  [TestCase(IrBinaryOp.Add, IrReductionKind.Add, 0L)]
  [TestCase(IrBinaryOp.Mul, IrReductionKind.Multiply, 1L)]
  [TestCase(IrBinaryOp.And, IrReductionKind.And, -1L)]
  [TestCase(IrBinaryOp.Or, IrReductionKind.Or, 0L)]
  [TestCase(IrBinaryOp.Xor, IrReductionKind.Xor, 0L)]
  public void Fold_GivenAnIntegerOperator_ThenReportsDescriptor(IrBinaryOp op, IrReductionKind kind, long identity) {
    var f = Build();
    var update = f.Body.Append(new IrBinary(op, f.Input, f.Accumulator));
    Finish(f, f.Body, update);

    var analysis = f.Analyses.Get(IrAnalyses.Reductions);
    var result = analysis.ReductionFor(f.Accumulator);
    Assert.That(result, Is.Not.Null);
    Assert.Multiple(() => {
      Assert.That(result!.Kind, Is.EqualTo(kind));
      Assert.That(result.Identity.Value, Is.EqualTo(identity));
      Assert.That(result.InitialValue, Is.SameAs(f.Seed));
      Assert.That(result.Input, Is.SameAs(f.Input));
      Assert.That(result.Update, Is.SameAs(update));
      Assert.That(analysis.ReductionsFor(f.Analyses.Get(IrAnalyses.Loops).Loops.Single()), Has.Count.EqualTo(1));
      Assert.That(IrVerifier.Verify(f.Function), Is.Empty);
      Assert.That(f.Analyses.Get(IrAnalyses.Reductions), Is.SameAs(analysis));
    });
  }

  [TestCase(IrCmpPred.Slt, false, false, IrReductionKind.SignedMin, 32767L)]
  [TestCase(IrCmpPred.Sge, false, false, IrReductionKind.SignedMax, -32768L)]
  [TestCase(IrCmpPred.Ugt, false, false, IrReductionKind.UnsignedMax, 0L)]
  [TestCase(IrCmpPred.Ule, false, false, IrReductionKind.UnsignedMin, -1L)]
  [TestCase(IrCmpPred.Sgt, true, false, IrReductionKind.SignedMin, 32767L)]
  [TestCase(IrCmpPred.Sgt, false, true, IrReductionKind.SignedMin, 32767L)]
  public void Select_GivenOrderedComparison_ThenClassifiesExtremum(IrCmpPred pred, bool swap, bool invert,
      IrReductionKind kind, long identity) {
    var f = Build();
    var compare = f.Body.Append(new IrCmp(pred, swap ? f.Accumulator : f.Input, swap ? f.Input : f.Accumulator));
    var update = f.Body.Append(new IrSelect(compare, invert ? f.Accumulator : f.Input,
      invert ? f.Input : f.Accumulator));
    Finish(f, f.Body, update);

    var result = f.Analyses.Get(IrAnalyses.Reductions).ReductionFor(f.Accumulator);
    Assert.That(result, Is.Not.Null);
    Assert.Multiple(() => {
      Assert.That(result!.Kind, Is.EqualTo(kind));
      Assert.That(result.Identity.Value, Is.EqualTo(identity));
      Assert.That(IrVerifier.Verify(f.Function), Is.Empty);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Branch_GivenConditionalUpdate_ThenClassifiesMaximum(bool triangle) {
    var f = Build();
    var take = f.Function.AddBlock(new IrBasicBlock("take"));
    var keep = triangle ? f.Body : f.Function.AddBlock(new IrBasicBlock("keep"));
    var merge = f.Function.AddBlock(new IrBasicBlock("merge"));
    var compare = f.Body.Append(new IrCmp(IrCmpPred.Sgt, f.Input, f.Accumulator));
    f.Body.Append(new IrCondBr(compare, take, triangle ? merge : keep));
    take.Append(new IrBr(merge));
    if (!triangle)
      keep.Append(new IrBr(merge));
    var update = merge.AppendPhi(new IrPhi(IrType.I16));
    update.AddIncoming(f.Input, take);
    update.AddIncoming(f.Accumulator, keep);
    Finish(f, merge, update);

    var result = f.Analyses.Get(IrAnalyses.Reductions).ReductionFor(f.Accumulator);
    Assert.That(result?.Kind, Is.EqualTo(IrReductionKind.SignedMax));
    Assert.That(IrVerifier.Verify(f.Function), Is.Empty);
  }

  [TestCase(IrBinaryOp.Sub)]
  [TestCase(IrBinaryOp.SDiv)]
  [TestCase(IrBinaryOp.Shl)]
  public void Fold_GivenNonAssociativeOperator_ThenRejects(IrBinaryOp op) {
    var f = Build();
    Finish(f, f.Body, f.Body.Append(new IrBinary(op, f.Accumulator, f.Input)));
    Assert.That(f.Analyses.Get(IrAnalyses.Reductions).ReductionFor(f.Accumulator), Is.Null);
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Fold_GivenDependentInputOrObservedAccumulator_ThenRejects(bool dependent) {
    var f = Build();
    var extra = f.Body.Append(new IrBinary(IrBinaryOp.Add, f.Accumulator, f.Input));
    Finish(f, f.Body, f.Body.Append(new IrBinary(IrBinaryOp.Xor, f.Accumulator, dependent ? extra : f.Input)));
    Assert.That(f.Analyses.Get(IrAnalyses.Reductions).ReductionFor(f.Accumulator), Is.Null);
  }

  [Test]
  public void Fold_GivenConstantCount_ThenRecognizesItButNotLoopCounter() {
    var f = Build();
    Finish(f, f.Body, f.Body.Append(new IrBinary(IrBinaryOp.Add, f.Accumulator, new IrConstantInt(IrType.I16, 1))));
    var analysis = f.Analyses.Get(IrAnalyses.Reductions);
    Assert.That(analysis.ReductionFor(f.Accumulator)?.Kind, Is.EqualTo(IrReductionKind.Add));
    Assert.That(analysis.ReductionFor(f.Counter), Is.Null);
  }

  [Test]
  public void Fold_GivenFloatingPoint_ThenRejects() {
    var f = Build(IrType.F64);
    Finish(f, f.Body, f.Body.Append(new IrBinary(IrBinaryOp.FAdd, f.Accumulator, f.Input)));
    Assert.That(f.Analyses.Get(IrAnalyses.Reductions).ReductionFor(f.Accumulator), Is.Null);
  }

  private static Fixture Build(IrType? type = null) {
    type ??= IrType.I16;
    var limit = new IrArgument(IrType.I16, 0, "limit");
    var fn = new IrFunction("fold", type, [limit]);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var accumulator = header.AppendPhi(new IrPhi(type));
    header.Append(new IrCondBr(header.Append(new IrCmp(IrCmpPred.Slt, counter, limit)), body, exit));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    IrValue seed = type.IsFloat ? new IrConstantFloat(type, 3) : new IrConstantInt(type, 3);
    accumulator.AddIncoming(seed, entry);
    IrValue input = type.IsFloat ? new IrConstantFloat(type, 2) : counter;
    exit.Append(new IrRet(accumulator));
    return new(fn, new IrAnalysisManager(fn), header, body, counter, accumulator, seed, input);
  }

  private static void Finish(Fixture f, IrBasicBlock latch, IrInstruction update) {
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, f.Counter, new IrConstantInt(IrType.I16, 1)));
    latch.Append(new IrBr(f.Header));
    f.Counter.AddIncoming(next, latch);
    f.Accumulator.AddIncoming(update, latch);
  }

  private sealed record Fixture(IrFunction Function, IrAnalysisManager Analyses, IrBasicBlock Header,
    IrBasicBlock Body, IrPhi Counter, IrPhi Accumulator, IrValue Seed, IrValue Input);
}
