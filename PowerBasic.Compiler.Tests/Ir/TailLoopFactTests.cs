using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class TailLoopFactTests {

  [Test]
  public void Run_GivenGuardedTailArgument_ThenOnlyThatEdgeBecomesConstant() {
    var n = new IrArgument(IrType.I16, 0, "n");
    var carried = new IrArgument(IrType.I16, 1, "carried");
    var function = new IrFunction("walk", IrType.Void, [n, carried]);
    var header = function.CreateBlock("header");
    var tail = function.CreateBlock("tail");
    var exit = function.CreateBlock("exit");
    var guard = new IrBuilder(header);
    guard.CondBr(guard.Cmp(IrCmpPred.Eq, n, new IrConstantInt(IrType.I16, 4)), tail, exit);
    var body = new IrBuilder(tail);
    body.Call(IrType.Void, function, n, n);
    body.Ret();
    new IrBuilder(exit).Ret();

    Assert.That(TailRecursion.Run(function), Is.EqualTo(1));
    var phi = header.Phis.Single();
    var analyses = new IrAnalysisManager(function);
    var loop = analyses.Get(IrAnalyses.Loops).Loops.Single();

    Assert.Multiple(() => {
      Assert.That(phi.IncomingFrom(function.Entry!), Is.SameAs(carried));
      Assert.That(phi.IncomingFrom(tail), Is.TypeOf<IrConstantInt>());
      Assert.That((phi.IncomingFrom(tail) as IrConstantInt)?.Value, Is.EqualTo(4));
      Assert.That(loop.Header, Is.SameAs(header));
      Assert.That(loop.Latches, Does.Contain(tail));
      Assert.That(analyses.Get(IrAnalyses.Ranges)!.RangeOf(phi), Is.EqualTo(ValueRange.OfType(IrType.I16)),
        "the initial activation may have any value");
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenCountedTailLoop_ThenTheOrdinaryLoopAnalysesFindItsRecurrence() {
    var n = new IrArgument(IrType.I16, 0, "n");
    var module = new IrModule("tail-loop") { OwnsProcedureAbi = true };
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var function = module.AddFunction(new IrFunction("count", IrType.Void, [n]));
    var observe = module.AddFunction(new IrFunction("observe", IrType.Void,
      [new IrArgument(IrType.I1, 0, "safe"), new IrArgument(IrType.I1, 1, "unknown")]));
    var caller = new IrBuilder(main.CreateBlock("entry"));
    caller.Call(IrType.Void, function, new IrConstantInt(IrType.I16, 2));
    caller.Ret();
    var header = function.CreateBlock("header");
    var tail = function.CreateBlock("tail");
    var exit = function.CreateBlock("exit");
    var guard = new IrBuilder(header);
    guard.CondBr(guard.Cmp(IrCmpPred.Slt, n, new IrConstantInt(IrType.I16, 10)), tail, exit);
    var body = new IrBuilder(tail);
    var impossible = body.Cmp(IrCmpPred.Slt, n, new IrConstantInt(IrType.I16, 2));
    var possible = body.Cmp(IrCmpPred.Slt, n, new IrConstantInt(IrType.I16, 5));
    var observation = body.Call(IrType.Void, observe, impossible, possible);
    var next = body.Binary(IrBinaryOp.Add, n, new IrConstantInt(IrType.I16, 1));
    body.Call(IrType.Void, function, next);
    body.Ret();
    new IrBuilder(exit).Ret();

    Assert.That(TailRecursion.Run(function), Is.EqualTo(1));
    var phi = header.Phis.Single();
    Assert.That(IpConstantProp.Run(module), Is.GreaterThan(0));
    var analyses = new IrAnalysisManager(function);
    var loop = analyses.Get(IrAnalyses.Loops).Loops.Single();
    var range = analyses.Get(IrAnalyses.Facts).RangeAt(phi, tail);

    Assert.Multiple(() => {
      Assert.That(analyses.Get(IrAnalyses.ScalarEvolution).RecurrenceFor(phi)?.Update, Is.SameAs(next));
      Assert.That(analyses.Get(IrAnalyses.ScalarEvolution).ExactTripCount(loop), Is.EqualTo(8));
      Assert.That(range, Is.EqualTo(new ValueRange(2, 9)));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });

    Assert.That(RangeCheckElim.Run(function), Is.GreaterThan(0));
    Assert.Multiple(() => {
      Assert.That(observation.GetOperand(1), Is.TypeOf<IrConstantInt>());
      Assert.That((observation.GetOperand(1) as IrConstantInt)?.Value, Is.Zero);
      Assert.That(observation.GetOperand(2), Is.SameAs(possible), "a check that can fail must remain");
    });
  }

  [TestCase(IrBinaryOp.Add, 8, true)]
  [TestCase(IrBinaryOp.Sub, 8, true)]
  [TestCase(IrBinaryOp.Add, 3, false)]
  public void KnownBits_GivenConstantStrideTailLoop_ThenPreservesOnlyInvariantLowBits(
      IrBinaryOp op, int step, bool preserves) {
    var n = new IrArgument(IrType.I16, 0, "n");
    var function = new IrFunction("step", IrType.Void, [n]);
    var header = function.CreateBlock("header");
    var tail = function.CreateBlock("tail");
    var exit = function.CreateBlock("exit");
    var guard = new IrBuilder(header);
    guard.CondBr(guard.Cmp(IrCmpPred.Ne, n, new IrConstantInt(IrType.I16, 0)), tail, exit);
    var body = new IrBuilder(tail);
    var next = body.Binary(op, n, new IrConstantInt(IrType.I16, step));
    body.Call(IrType.Void, function, next);
    body.Ret();
    new IrBuilder(exit).Ret();

    Assert.That(TailRecursion.Run(function), Is.EqualTo(1));
    var phi = header.Phis.Single();
    n.ReplaceAllUsesWith(new IrConstantInt(IrType.I16, 5));
    var bits = new IrAnalysisManager(function).Get(IrAnalyses.KnownBits).For(phi);
    Assert.Multiple(() => {
      Assert.That(bits.AreOne(5), Is.EqualTo(preserves));
      Assert.That(bits.AreZero(2), Is.EqualTo(preserves));
      Assert.That(bits.AreZero(8), Is.False, "higher bits can change even on an aligned stride");
    });
  }

  [TestCase(true, 8)]
  [TestCase(false, 1)]
  public void Alignment_GivenPhiWithGuardedIncomingPointers_ThenAllEdgesMustProveAlignment(
      bool guardSecond, int expected) {
    var p = new IrArgument(IrType.Ptr, 0, "p");
    var q = new IrArgument(IrType.Ptr, 1, "q");
    var choose = new IrArgument(IrType.I1, 2, "choose");
    var function = new IrFunction("join", IrType.Void, [p, q, choose]);
    var entry = function.CreateBlock("entry");
    var checkP = function.CreateBlock("check.p");
    var checkQ = function.CreateBlock("check.q");
    var fromP = function.CreateBlock("from.p");
    var fromQ = function.CreateBlock("from.q");
    var join = function.CreateBlock("join");
    var exit = function.CreateBlock("exit");
    new IrBuilder(entry).CondBr(choose, checkP, checkQ);
    Guard(checkP, p, fromP, exit);
    if (guardSecond)
      Guard(checkQ, q, fromQ, exit);
    else
      new IrBuilder(checkQ).Br(fromQ);
    new IrBuilder(fromP).Br(join);
    new IrBuilder(fromQ).Br(join);
    var phi = join.AppendPhi(new IrPhi(IrType.Ptr));
    phi.AddIncoming(p, fromP);
    phi.AddIncoming(q, fromQ);
    new IrBuilder(join).Ret();
    new IrBuilder(exit).Ret();

    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Facts);
    Assert.That(facts.AlignmentAt(phi, join), Is.EqualTo(expected));
  }

  private static void Guard(IrBasicBlock block, IrValue pointer, IrBasicBlock yes, IrBasicBlock no) {
    var bits = block.Append(new IrCast(IrCastOp.PtrToInt, pointer, IrType.U32));
    var low = block.Append(new IrBinary(IrBinaryOp.And, bits, new IrConstantInt(IrType.U32, 7)));
    var comparison = block.Append(new IrCmp(IrCmpPred.Eq, low, new IrConstantInt(IrType.U32, 0)));
    block.Append(new IrCondBr(comparison, yes, no));
  }

  [Test]
  public void Standard_GivenTailCalls_ThenLoopFormationPrecedesLoopOptimization() {
    var plan = IrMiddleEndPipeline.Standard().PassPlan.Select(pass => pass.Name).ToList();
    Assert.That(plan.IndexOf("tailrec-early"), Is.GreaterThan(plan.IndexOf("mem2reg")));
    Assert.That(plan.IndexOf("tailrec-early"), Is.LessThan(plan.IndexOf("unroll")));
    Assert.That(plan.IndexOf("tailrec"), Is.GreaterThan(plan.IndexOf("simplifycfg")));
    Assert.That(IrMiddleEndPipeline.Legalize().PassPlan.Any(pass => pass.Name.StartsWith("tailrec")), Is.False);
  }
}
