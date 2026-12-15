using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopPrefixEvaluationTests {

  private static (IrFunction Function, IrPhi Counter, IrPhi Accumulator) Build(
      int start = 1, int step = 1, bool unknown = false, bool sideEffect = false) {
    var bound = new IrArgument(IrType.I16, 0, "bound");
    var fn = new IrFunction("work", IrType.I16, [bound]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    var acc = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(step > 0 ? IrCmpPred.Sle : IrCmpPred.Sge, counter, bound));
    header.Append(new IrCondBr(test, body, exit));
    var product = body.Append(new IrBinary(IrBinaryOp.Mul, acc, unknown ? bound : counter));
    if (sideEffect)
      body.Append(new IrCall(IrType.Void, new IrFunction("observe", IrType.Void), []));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, step)));
    body.Append(new IrBr(header));
    counter.AddIncoming(new IrConstantInt(IrType.I16, start), entry);
    counter.AddIncoming(next, body);
    acc.AddIncoming(new IrConstantInt(IrType.I16, 1), entry);
    acc.AddIncoming(product, body);
    exit.Append(new IrRet(acc));
    return (fn, counter, acc);
  }

  [TestCase(1, 1, new long[] { 1, 1, 2, 6, 24 }, new long[] { 1, 2, 3, 4, 5 })]
  [TestCase(4, -1, new long[] { 1, 4, 12, 24, 24 }, new long[] { 4, 3, 2, 1, 0 })]
  public void GivenRuntimeBound_WhenEvaluated_ThenEveryPrefixStateIsExact(
      int start, int step, long[] accumulators, long[] counters) {
    var (fn, counter, acc) = Build(start, step);

    Assert.That(LoopUnroll.RunPrefixEvaluation(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var join = fn.Blocks.Single(b => b.Label.StartsWith("prefix.join", StringComparison.Ordinal));
    var states = join.Phis.ToArray();
    Assert.That(states, Has.Length.EqualTo(2));
    Assert.That(states[0].Operands.Cast<IrConstantInt>().Select(c => c.Value), Is.EqualTo(counters));
    Assert.That(states[1].Operands.Cast<IrConstantInt>().Select(c => c.Value), Is.EqualTo(accumulators));
    Assert.That(counter.IncomingFrom(join), Is.SameAs(states[0]));
    Assert.That(acc.IncomingFrom(join), Is.SameAs(states[1]));
    Assert.That(fn.Blocks.Count(b => b.Label.StartsWith("prefix.guard", StringComparison.Ordinal)),
      Is.EqualTo(4));
    Assert.That(fn.Blocks.Single(b => b.Label == "exit").Terminator, Is.TypeOf<IrRet>());
    Assert.That(LoopUnroll.RunPrefixEvaluation(fn), Is.Zero, "the residual loop must not be peeled again");
  }

  [Test]
  public void GivenWrappingCounter_WhenEvaluated_ThenSnapshotsKeepMachineWidth() {
    var (fn, _, _) = Build(short.MaxValue - 1);
    Assert.That(LoopUnroll.RunPrefixEvaluation(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var join = fn.Blocks.Single(b => b.Label.StartsWith("prefix.join", StringComparison.Ordinal));
    Assert.That(join.Phis.First().Operands.Cast<IrConstantInt>().Select(c => c.Value),
      Is.EqualTo(new long[] { 32766, 32767, -32768, -32767, -32766 }));
  }

  [TestCase(true, false)]
  [TestCase(false, true)]
  public void GivenUnknownOrObservableBody_WhenEvaluated_ThenOriginalLoopIsUntouched(bool unknown, bool sideEffect) {
    var (fn, counter, acc) = Build(unknown: unknown, sideEffect: sideEffect);
    var blocks = fn.Blocks.ToArray();
    var users = counter.Users.ToArray();
    var accumulatorUsers = acc.Users.ToArray();

    Assert.That(LoopUnroll.RunPrefixEvaluation(fn), Is.Zero);
    Assert.That(fn.Blocks, Is.EqualTo(blocks));
    Assert.That(counter.Users, Is.EqualTo(users));
    Assert.That(acc.Users, Is.EqualTo(accumulatorUsers));
  }
}
