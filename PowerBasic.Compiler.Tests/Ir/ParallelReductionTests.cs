using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// O0312 — reduction recognition for hosted parallel-loop lowering. The tests deliberately exercise
/// the proof boundary: associative integer folds are descriptors; floats, non-associative operators
/// and observable running totals are not.
/// </summary>
[TestFixture]
public sealed class ParallelReductionTests {

  [TestCase(IrBinaryOp.Add, 0L)]
  [TestCase(IrBinaryOp.Mul, 1L)]
  [TestCase(IrBinaryOp.And, -1L)]
  [TestCase(IrBinaryOp.Or, 0L)]
  [TestCase(IrBinaryOp.Xor, 0L)]
  public void Reduction_GivenAnAssociativeIntegerOperator_ThenItIsRecognized(IrBinaryOp op, long identity) {
    var fixture = Build(op);

    var reductions = ParallelReduction.Analyze(fixture.Fn);

    Assert.That(reductions, Has.Count.EqualTo(1));
    var reduction = reductions[0];
    Assert.Multiple(() => {
      Assert.That(reduction.Accumulator, Is.SameAs(fixture.Accumulator));
      Assert.That(reduction.Update, Is.SameAs(fixture.Update));
      Assert.That(reduction.Input, Is.SameAs(fixture.Input));
      Assert.That(reduction.Identity.Value, Is.EqualTo(identity));
      Assert.That(reduction.Trips, Is.EqualTo(64));
      Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    });
  }

  [Test]
  public void Reduction_GivenTheAccumulatorIsTheRightOperand_ThenItIsRecognized() {
    var fixture = Build(IrBinaryOp.Xor, commute: true);

    var reduction = ParallelReduction.Analyze(fixture.Fn).Single();

    Assert.That(reduction.Input, Is.SameAs(fixture.Input));
  }

  [Test]
  public void Reduction_GivenAnUnsignedAnd_ThenItsIdentityIsTheAllOnesPattern() {
    var fixture = Build(IrBinaryOp.And, type: IrType.U16);

    var reduction = ParallelReduction.Analyze(fixture.Fn).Single();

    Assert.That(reduction.Identity.ZeroExtended, Is.EqualTo(0xffffUL));
  }

  [TestCase(IrBinaryOp.Sub)]
  [TestCase(IrBinaryOp.SDiv)]
  [TestCase(IrBinaryOp.SRem)]
  [TestCase(IrBinaryOp.Shl)]
  public void Reduction_GivenANonAssociativeOperator_ThenItIsRejected(IrBinaryOp op) {
    var fixture = Build(op);

    Assert.That(ParallelReduction.Analyze(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Reduction_GivenFloatingPointAddition_ThenItIsRejected() {
    var fixture = Build(IrBinaryOp.FAdd, type: IrType.F64);

    Assert.That(ParallelReduction.Analyze(fixture.Fn), Is.Empty,
      "parallel regrouping changes floating-point rounding without an explicit relaxed-FP contract");
  }

  [Test]
  public void Reduction_GivenTheRunningAccumulatorIsReadInsideTheLoop_ThenItIsRejected() {
    var fixture = Build(IrBinaryOp.Add, observeAccumulator: true);

    Assert.That(ParallelReduction.Analyze(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Reduction_GivenItsInputDependsOnTheAccumulator_ThenItIsRejected() {
    var fixture = Build(IrBinaryOp.Add, inputDependsOnAccumulator: true);

    Assert.That(ParallelReduction.Analyze(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Function_GivenAnArmedErrorHandler_ThenAnalysisDeclines() {
    var fixture = Build(IrBinaryOp.Add);
    fixture.Fn.HasErrorHandler = true;

    Assert.That(ParallelReduction.Analyze(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Analyze_GivenNull_ThenItThrows() {
    Assert.That(() => ParallelReduction.Analyze(null!), Throws.ArgumentNullException);
  }

  [TestCase(IrBinaryOp.Add, "add")]
  [TestCase(IrBinaryOp.Mul, "mul")]
  [TestCase(IrBinaryOp.And, "and")]
  [TestCase(IrBinaryOp.Or, "or")]
  [TestCase(IrBinaryOp.Xor, "xor")]
  public void LargeReduction_WhenVersioned_ThenJoinsTheWorkerResultAndOriginalAccumulator(IrBinaryOp op, string suffix) {
    var fixture = Build(op, trips: 2048, initial: 17);
    var module = new IrModule("parallel-reduction");
    module.AddFunction(fixture.Fn);
    Assert.That(IrVerifier.Verify(module), Is.Empty);

    Assert.That(ParallelLoopVersioning.Run(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var entry = fixture.Fn.Blocks[0];
    var branch = (IrCondBr)entry.Terminator!;
    Assert.That(branch.IfFalse, Is.SameAs(fixture.Accumulator.Parent));
    var call = branch.IfTrue.Instructions.OfType<IrCall>().Single();
    Assert.That(call.Callee, Is.SameAs(module.FindFunction("rt_parallel_reduce_" + suffix)));
    Assert.That(call.Args.ElementAt(3).Type, Is.EqualTo(IrType.U64));
    var helper = (IrFunction)call.Args.ElementAt(4);
    Assert.That(helper.ReturnType, Is.EqualTo(IrType.U64));
    var exit = ((IrBr)branch.IfTrue.Terminator!).Target;
    var merge = exit.Phis.Single();
    Assert.That(merge.IncomingFrom(branch.IfFalse), Is.SameAs(fixture.Accumulator));
    Assert.That(merge.IncomingFrom(branch.IfTrue), Is.Not.Null);
    Assert.That(((IrRet)exit.Terminator!).Value, Is.SameAs(merge));
    Assert.That(CEmitter.Emit(module), Does.Contain("rt_parallel_reduce_" + suffix));
    Assert.That(LlvmEmitter.Emit(module), Does.Contain("@rt_parallel_reduce_" + suffix));
    Assert.That(ParallelLoopVersioning.Run(module), Is.Zero);
  }

  [TestCase(IrBinaryOp.Add, 1023, false)]
  [TestCase(IrBinaryOp.Sub, 2048, false)]
  [TestCase(IrBinaryOp.Add, 2048, true)]
  public void IneligibleReduction_WhenVersioningRuns_ThenRetainsOnlyTheSequentialLoop(
      IrBinaryOp op, int trips, bool observed) {
    var fixture = Build(op, trips: trips, observeAccumulator: observed);
    var module = new IrModule("parallel-reduction");
    module.AddFunction(fixture.Fn);

    Assert.That(ParallelLoopVersioning.Run(module), Is.Zero);
    Assert.That(module.FindFunction("rt_parallel_should_run"), Is.Null);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  internal static IrModule BuildHostedReduction(IrBinaryOp op, IrType type) {
    var module = new IrModule("parallel-reduction");
    module.AddFunction(Build(op, type, trips: 2048, initial: -13).Fn);
    return module;
  }

  [TestCase(IrBinaryOp.Add, 0L)]
  [TestCase(IrBinaryOp.Mul, 1L)]
  [TestCase(IrBinaryOp.And, -1L)]
  [TestCase(IrBinaryOp.Or, 0L)]
  [TestCase(IrBinaryOp.Xor, 0L)]
  public void Split_GivenAnExactIntegerReduction_WhenPentiumSpeed_ThenFourIndependentLanes(
      IrBinaryOp op, long identity) {
    var fixture = Build(op, initial: 13);
    var cost = new TargetCost(CpuTier.Pentium, CostObjective.Speed);

    var expected = Evaluate(fixture.Fn);
    Assert.That(MultipleAccumulators.Run(fixture.Fn, cost), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    var header = fixture.Accumulator.Parent!;
    var lanes = header.Phis.Skip(1).ToArray();
    Assert.That(lanes, Has.Length.EqualTo(4));
    var entry = header.Predecessors.Single(block => block.Label == "entry");
    var latch = header.Predecessors.Single(block => block.Label == "body");
    Assert.That(lanes.Select(phi => ((IrConstantInt)phi.IncomingFrom(entry)!).Value),
      Is.EqualTo(new[] { 13L, identity, identity, identity }));
    foreach (var lane in lanes) {
      var update = (IrBinary)lane.IncomingFrom(latch)!;
      Assert.That(update.Op, Is.EqualTo(op));
      Assert.That(update.Operands, Does.Contain(lane));
      Assert.That(update.Operands.OfType<IrPhi>().Intersect(lanes), Is.EqualTo(new[] { lane }));
    }
    Assert.That(MultipleAccumulators.Run(fixture.Fn, cost), Is.Zero);
    Assert.That(Evaluate(fixture.Fn), Is.EqualTo(expected), "the grouped SSA executes the same width-wrapped fold");
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed)]
  [TestCase(CpuTier.I80486, CostObjective.Speed)]
  [TestCase(CpuTier.Pentium, CostObjective.Balanced)]
  [TestCase(CpuTier.P6, CostObjective.Size)]
  public void Split_GivenAnUnprofitableTarget_ThenTheLoopStaysSerial(CpuTier tier, CostObjective objective) {
    var fixture = Build(IrBinaryOp.Add);

    Assert.That(MultipleAccumulators.Run(fixture.Fn, new TargetCost(tier, objective)), Is.Zero);
    Assert.That(fixture.Accumulator.Parent!.Phis.Count(), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [TestCase(4)]
  [TestCase(63)]
  [TestCase(0)]
  public void Split_GivenAnUnsupportedTripCount_ThenTheLoopStaysSerial(int trips) {
    var fixture = Build(IrBinaryOp.Add, trips: trips);

    Assert.That(MultipleAccumulators.Run(fixture.Fn, new TargetCost(CpuTier.Pentium, CostObjective.Speed)),
      Is.Zero);
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
  }

  [Test]
  public void Split_GivenAnObservableRunningTotalOrFloat_ThenTheLoopStaysSerial() {
    var cost = new TargetCost(CpuTier.Pentium, CostObjective.Speed);

    Assert.That(MultipleAccumulators.Run(Build(IrBinaryOp.Add, observeAccumulator: true).Fn, cost), Is.Zero);
    Assert.That(MultipleAccumulators.Run(Build(IrBinaryOp.FAdd, type: IrType.F64).Fn, cost), Is.Zero);
  }

  [TestCase(32)]
  [TestCase(64)]
  [TestCase(1000)]
  public void Split_GivenWrappingSumAndFinalCounter_ThenBothMatchTheSerialLoop(int trips) {
    var fixture = Build(IrBinaryOp.Add, trips: trips, initial: 32760);
    var counter = fixture.Accumulator.Parent!.Phis.First();
    var exit = fixture.Fn.Blocks.Single(block => block.Label == "exit");
    var ret = exit.Terminator!;
    var result = exit.InsertBefore(new IrBinary(IrBinaryOp.Xor, fixture.Accumulator, counter), ret);
    ret.SetOperand(0, result);
    var expected = Evaluate(fixture.Fn);

    Assert.That(MultipleAccumulators.Run(fixture.Fn, new TargetCost(CpuTier.P6, CostObjective.Speed)),
      Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    Assert.That(Evaluate(fixture.Fn), Is.EqualTo(expected));
  }

  // Reuse the production integer evaluator instead of building a second interpreter for the test.
  private static long Evaluate(IrFunction reduction) {
    var module = new IrModule("reduction-test");
    module.AddFunction(reduction);
    var caller = module.AddFunction(new IrFunction("caller", reduction.ReturnType));
    var block = caller.CreateBlock("entry");
    var call = block.Append(new IrCall(reduction.ReturnType, reduction, []));
    var ret = block.Append(new IrRet(call));
    Assert.That(PureCallEvaluation.Run(module), Is.EqualTo(1));
    Assert.That(ret.Value, Is.TypeOf<IrConstantInt>());
    return ((IrConstantInt)ret.Value!).Value;
  }

  [Test]
  public void Analyze_GivenSharedManager_ThenReusesCachedReductionFacts() {
    var fixture = Build(IrBinaryOp.Add);
    var analyses = new IrAnalysisManager(fixture.Fn);
    var shared = analyses.Get(IrAnalyses.Reductions);
    var result = ParallelReduction.Analyze(fixture.Fn, analyses).Single();

    Assert.Multiple(() => {
      Assert.That(result.Identity, Is.SameAs(shared.ReductionFor(fixture.Accumulator)!.Identity));
      Assert.That(analyses.Get(IrAnalyses.Reductions), Is.SameAs(shared));
      Assert.That(IrVerifier.Verify(fixture.Fn), Is.Empty);
    });
  }

  [Test]
  public void Analyze_GivenManagerForAnotherFunction_ThenRejectsIt() {
    var fixture = Build(IrBinaryOp.Add);
    var analyses = new IrAnalysisManager(Build(IrBinaryOp.Add).Fn);

    Assert.That(() => ParallelReduction.Analyze(fixture.Fn, analyses), Throws.ArgumentException);
  }

  private static Fixture Build(IrBinaryOp op, IrType? type = null, bool commute = false,
      bool observeAccumulator = false, bool inputDependsOnAccumulator = false, int trips = 64, long initial = 0) {
    type ??= IrType.I16;
    var fn = new IrFunction("reduction", type);
    var entry = fn.AddBlock(new IrBasicBlock("entry"));
    var header = fn.AddBlock(new IrBasicBlock("header"));
    var body = fn.AddBlock(new IrBasicBlock("body"));
    var exit = fn.AddBlock(new IrBasicBlock("exit"));
    entry.Append(new IrBr(header));

    var counter = header.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    var accumulator = header.AppendPhi(new IrPhi(type) { Name = "acc" });
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, trips)));
    header.Append(new IrCondBr(test, body, exit));

    var nextCounter = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    IrValue index = counter;
    if (type.IsInteger && type.Bits != counter.Type.Bits)
      index = body.Append(new IrCast(type.Bits < counter.Type.Bits ? IrCastOp.Trunc : IrCastOp.ZExt, counter, type));
    IrValue input = type.IsFloat
      ? new IrConstantFloat(type, 1.25)
      : body.Append(new IrBinary(op == IrBinaryOp.Mul ? IrBinaryOp.Or : IrBinaryOp.Xor,
        index, new IrConstantInt(type, op == IrBinaryOp.Mul ? 1 : 7)));
    if (inputDependsOnAccumulator)
      input = body.Append(new IrBinary(type.IsFloat ? IrBinaryOp.FAdd : IrBinaryOp.Add, accumulator, input));
    if (observeAccumulator)
      body.Append(new IrBinary(type.IsFloat ? IrBinaryOp.FAdd : IrBinaryOp.Add, accumulator,
        type.IsFloat ? new IrConstantFloat(type, 2) : new IrConstantInt(type, 2)));

    var update = body.Append(commute
      ? new IrBinary(op, input, accumulator)
      : new IrBinary(op, accumulator, input));
    body.Append(new IrBr(header));
    exit.Append(new IrRet(accumulator));

    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    counter.AddIncoming(nextCounter, body);
    accumulator.AddIncoming(type.IsFloat ? new IrConstantFloat(type, 0) : new IrConstantInt(type, initial), entry);
    accumulator.AddIncoming(update, body);

    return new(fn, accumulator, update, input);
  }

  private sealed record Fixture(IrFunction Fn, IrPhi Accumulator, IrBinary Update, IrValue Input);
}
