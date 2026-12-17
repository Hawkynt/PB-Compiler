using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AffineInductionCongruenceTests {

  private sealed record LoopFixture(
    IrFunction Function, IrBasicBlock Entry, IrBasicBlock Header, IrBasicBlock Body,
    IrBasicBlock Exit, IrPhi Leader, IrPhi Candidate, IrBinary Update, IrRet Return);

  private static IrConstantInt Constant(long value) => new(IrType.I16, value);

  private static LoopFixture CreateLoop(
      IrValue first, IrValue second, IrValue step, IrValue otherStep, params IrArgument[] arguments) {
    var fn = new IrFunction("f", second.Type, arguments);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");

    // The test may supply an invariant arithmetic expression for either step.
    foreach (var value in new[] { first, second, step, otherStep })
      if (value is IrBinary { Parent: null } binary)
        entry.Append(binary);
    entry.Append(new IrBr(header));

    var i = header.AppendPhi(new IrPhi(first.Type) { Name = "i" });
    var j = header.AppendPhi(new IrPhi(second.Type) { Name = "j" });
    var test = header.Append(new IrCmp(IrCmpPred.Slt, i, new IrConstantInt(i.Type, 32)));
    header.Append(new IrCondBr(test, body, exit));
    var nextI = body.Append(new IrBinary(IrBinaryOp.Add, i, step));
    var nextJ = body.Append(new IrBinary(IrBinaryOp.Add, j, otherStep));
    body.Append(new IrBr(header));
    var ret = exit.Append(new IrRet(j));

    i.AddIncoming(first, entry);
    i.AddIncoming(nextI, body);
    j.AddIncoming(second, entry);
    j.AddIncoming(nextJ, body);
    return new(fn, entry, header, body, exit, i, j, nextJ, ret);
  }

  private static LoopFixture CreateConstantLoop(long first, long second, long step, long otherStep)
    => CreateLoop(Constant(first), Constant(second), Constant(step), Constant(otherStep));

  [TestCase(0, 0, 1, 2)]
  [TestCase(4, 17, 1, -1)]
  public void Run_GivenCheapAffineBodyRead_ThenOneCarriedPhiRemains(
      long first, long second, long step, long otherStep) {
    var loop = CreateConstantLoop(first, second, step, otherStep);
    var use = loop.Body.InsertBefore(new IrCmp(IrCmpPred.Ne, loop.Candidate, Constant(100)), loop.Update);
    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);

    Assert.That(PhiCongruence.Run(loop.Function), Is.EqualTo(1));

    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);
    Assert.That(loop.Header.Phis.Single(), Is.SameAs(loop.Leader));
    Assert.That(use.Lhs, Is.SameAs(loop.Return.Value));
    Assert.That(loop.Update.Parent, Is.Null);
    Assert.That(((IrInstruction)use.Lhs).Parent, Is.SameAs(loop.Header));

    for (var n = 0; n < 8; ++n)
      Assert.That(Evaluate(use.Lhs, loop.Leader, first + n * step),
        Is.EqualTo(unchecked((ushort)(second + n * otherStep))));
    Assert.That(InductionVariableSimplification.Run(loop.Function), Is.Zero,
      "the header reconstruction must not turn back into a carried phi");
  }

  [TestCase(3, 7, 1, 3)]
  [TestCase(32760, -32760, 6, -10)]
  [TestCase(5, 9, 3, 2)]
  [TestCase(0, 13, 1, 0)]
  public void Run_GivenAffineExitOnlyValue_ThenReconstructsOutsideTheLoop(
      long first, long second, long step, long otherStep) {
    var loop = CreateConstantLoop(first, second, step, otherStep);
    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);

    Assert.That(PhiCongruence.Run(loop.Function), Is.EqualTo(1));

    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);
    Assert.That(loop.Header.Phis.Single(), Is.SameAs(loop.Leader));
    Assert.That(loop.Update.Parent, Is.Null);
    Assert.That(loop.Header.Instructions.OfType<IrBinary>(), Is.Empty,
      "exit-only reconstruction must not add work to every iteration");
    for (var n = 0; n <= 100; ++n)
      Assert.That(Evaluate(loop.Return.Value!, loop.Leader, first + n * step),
        Is.EqualTo(unchecked((ushort)(second + n * otherStep))), $"iteration {n}");
    Assert.That(PhiCongruence.Run(loop.Function), Is.Zero);
  }

  [Test]
  public void Run_GivenInvariantStartsAndScaledSymbolicSteps_ThenBuildsInvariantOffset() {
    var start = new IrArgument(IrType.I16, 0, "start");
    var otherStart = new IrArgument(IrType.I16, 1, "otherStart");
    var step = new IrArgument(IrType.I16, 2, "step");
    var doubled = new IrBinary(IrBinaryOp.Add, step, step);
    var loop = CreateLoop(start, otherStart, step, doubled, start, otherStart, step);
    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);

    Assert.That(PhiCongruence.Run(loop.Function), Is.EqualTo(1));

    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);
    Assert.That(loop.Header.Phis.Single(), Is.SameAs(loop.Leader));
    Assert.That(loop.Update.Parent, Is.Null);
    var value = (IrBinary)loop.Return.Value!;
    Assert.That(value.Parent, Is.SameAs(loop.Exit));
    Assert.That(value.Op, Is.EqualTo(IrBinaryOp.Add));
    Assert.That(((IrInstruction)value.Rhs).Parent, Is.SameAs(loop.Entry));
  }

  [Test]
  public void Run_GivenUnrelatedSymbolicSteps_ThenRetainsBothRecurrences() {
    var step = new IrArgument(IrType.I16, 0, "step");
    var other = new IrArgument(IrType.I16, 1, "other");
    var loop = CreateLoop(Constant(0), Constant(1), step, other, step, other);

    Assert.That(PhiCongruence.Run(loop.Function), Is.Zero);
    Assert.That(loop.Header.Phis.Count(), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);
  }

  [Test]
  public void Run_GivenDifferentIntegerWidths_ThenDoesNotAssumeAnAffineBitDomain() {
    var loop = CreateLoop(Constant(0), new IrConstantInt(IrType.I32, 0),
      Constant(1), new IrConstantInt(IrType.I32, 2));

    Assert.That(PhiCongruence.Run(loop.Function), Is.Zero);
    Assert.That(loop.Header.Phis.Count(), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);
  }

  [Test]
  public void Run_GivenProfitableCarriedBodyValue_ThenDoesNotReintroduceAMultiplyAndAdd() {
    var loop = CreateConstantLoop(0, 7, 1, 3);
    loop.Body.InsertBefore(new IrCmp(IrCmpPred.Ne, loop.Candidate, Constant(100)), loop.Update);

    Assert.That(PhiCongruence.Run(loop.Function), Is.Zero);
    Assert.That(loop.Header.Phis.Count(), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);
  }

  [Test]
  public void Run_GivenNonInvertibleLeaderStep_ThenChoosesARepresentableDirection() {
    var loop = CreateConstantLoop(0, 0, 2, 1);

    Assert.That(PhiCongruence.Run(loop.Function), Is.EqualTo(1));
    Assert.That(loop.Header.Phis.Single(), Is.SameAs(loop.Candidate));
    Assert.That(loop.Leader.Parent, Is.Null);
    Assert.That(IrVerifier.Verify(loop.Function), Is.Empty);
  }

  private static ushort Evaluate(IrValue value, IrPhi leader, long current) {
    if (ReferenceEquals(value, leader))
      return unchecked((ushort)current);
    if (value is IrConstantInt constant)
      return unchecked((ushort)constant.Value);
    var binary = (IrBinary)value;
    var left = (long)Evaluate(binary.Lhs, leader, current);
    var right = (long)Evaluate(binary.Rhs, leader, current);
    return unchecked((ushort)(binary.Op switch {
      IrBinaryOp.Add => left + right,
      IrBinaryOp.Sub => left - right,
      IrBinaryOp.Mul => left * right,
      IrBinaryOp.Shl => left << (int)right,
      _ => throw new InvalidOperationException($"Unexpected affine operation: {binary.Op}"),
    }));
  }
}
