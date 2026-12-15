using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class SimplifyCfgPhiThreadingTests {

  [Test]
  public void Run_GivenPhiArithmetic_ThenEachEdgeBypassesTheComparison() {
    var fn = new IrFunction("f", IrType.I32, [new IrArgument(IrType.I1, 0, "c")]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    new IrBuilder(entry).CondBr(fn.Parameters[0], left, right);
    new IrBuilder(left).Br(join);
    new IrBuilder(right).Br(join);
    var j = new IrBuilder(join);
    var value = j.Phi(IrType.I32);
    value.AddIncoming(IrBuilder.ConstI32(1), left);
    value.AddIncoming(IrBuilder.ConstI32(3), right);
    var sum = j.Add(value, IrBuilder.ConstI32(2));
    j.CondBr(j.Cmp(IrCmpPred.Eq, sum, IrBuilder.ConstI32(3)), yes, no);
    new IrBuilder(yes).Ret(sum);
    new IrBuilder(no).Ret(sum);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    SimplifyCfg.Run(fn);

    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrCondBr>().Count(), Is.EqualTo(1));
      Assert.That(IrPrinter.Print(fn), Does.Contain("ret i32 3").And.Contain("ret i32 5"));
      Assert.That(fn.AllInstructions.OfType<IrBinary>(), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenCriticalEdgeWithExistingTarget_ThenPhiInputsStayDistinct() {
    var fn = new IrFunction("f", IrType.I32, [
      new IrArgument(IrType.I1, 0, "a"), new IrArgument(IrType.I1, 1, "b")]);
    var entry = fn.CreateBlock("entry");
    var pred = fn.CreateBlock("pred");
    var other = fn.CreateBlock("other");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    new IrBuilder(entry).CondBr(fn.Parameters[0], pred, other);
    new IrBuilder(pred).CondBr(fn.Parameters[1], join, yes);
    new IrBuilder(other).Br(join);
    var j = new IrBuilder(join);
    var condition = j.Phi(IrType.I1);
    condition.AddIncoming(IrBuilder.ConstBool(true), pred);
    condition.AddIncoming(IrBuilder.ConstBool(false), other);
    j.CondBr(condition, yes, no);
    var y = new IrBuilder(yes);
    var result = y.Phi(IrType.I32);
    result.AddIncoming(IrBuilder.ConstI32(7), pred);
    result.AddIncoming(IrBuilder.ConstI32(9), join);
    y.Ret(result);
    new IrBuilder(no).Ret(IrBuilder.ConstI32(11));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    SimplifyCfg.Run(fn);

    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(fn.Blocks.Any(block => block.Label == "join"), Is.False);
      var phi = fn.AllInstructions.OfType<IrPhi>().Single();
      Assert.That(phi.IncomingBlocks.Distinct().Count(), Is.EqualTo(2));
      Assert.That(phi.Operands.Cast<IrConstantInt>().Select(value => value.Value),
        Is.EquivalentTo(new long[] { 7, 9 }));
    });
  }

  [TestCase(1, true, true)]
  [TestCase(4, true, true)]
  [TestCase(5, true, false)]
  [TestCase(1, false, false)]
  public void Run_GivenNonconstantScalarWork_ThenDuplicationRespectsBudget(
      int work, bool allowDuplication, bool shouldThread) {
    var fn = new IrFunction("f", IrType.I32, [
      new IrArgument(IrType.I1, 0, "c"), new IrArgument(IrType.I32, 1, "x")]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    new IrBuilder(entry).CondBr(fn.Parameters[0], left, right);
    new IrBuilder(left).Br(join);
    new IrBuilder(right).Br(join);
    var j = new IrBuilder(join);
    var flag = j.Phi(IrType.I1);
    flag.AddIncoming(IrBuilder.ConstBool(true), left);
    flag.AddIncoming(IrBuilder.ConstBool(false), right);
    IrValue value = fn.Parameters[1];
    for (var i = 0; i < work; ++i)
      value = j.Add(value, IrBuilder.ConstI32(1));
    j.CondBr(flag, yes, no);
    new IrBuilder(yes).Ret(value);
    new IrBuilder(no).Ret(value);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    SimplifyCfg.Run(fn, allowDuplication);

    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrCondBr>().Count(), Is.EqualTo(shouldThread ? 1 : 2));
      Assert.That(fn.AllInstructions.OfType<IrBinary>().Count(), Is.EqualTo(shouldThread ? 2 * work : work));
    });
  }

  [Test]
  public void Run_GivenCallInJoin_ThenItIsNotBypassed() {
    var fn = new IrFunction("f", IrType.I32, [new IrArgument(IrType.I1, 0, "c")]);
    var callee = new IrFunction("effect", IrType.I32);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    new IrBuilder(entry).CondBr(fn.Parameters[0], left, right);
    new IrBuilder(left).Br(join);
    new IrBuilder(right).Br(join);
    var j = new IrBuilder(join);
    var flag = j.Phi(IrType.I1);
    flag.AddIncoming(IrBuilder.ConstBool(true), left);
    flag.AddIncoming(IrBuilder.ConstBool(false), right);
    j.Call(IrType.I32, callee);
    j.CondBr(flag, yes, no);
    new IrBuilder(yes).Ret(IrBuilder.ConstI32(1));
    new IrBuilder(no).Ret(IrBuilder.ConstI32(2));

    SimplifyCfg.Run(fn);

    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrCall>().Single().Parent, Is.SameAs(join));
      Assert.That(fn.AllInstructions.OfType<IrCondBr>().Count(), Is.EqualTo(2));
    });
  }

  [Test]
  public void Run_GivenSwitchAndUnknownPhiInput_ThenOnlyKnownEdgeIsThreaded() {
    var fn = new IrFunction("f", IrType.I32, [
      new IrArgument(IrType.I32, 0, "selector"), new IrArgument(IrType.I1, 1, "unknown")]);
    var entry = fn.CreateBlock("entry");
    var dynamic = fn.CreateBlock("dynamic");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    var dispatch = new IrBuilder(entry).Switch(fn.Parameters[0], dynamic);
    dispatch.AddCase(1, join);
    dispatch.AddCase(2, join);
    dispatch.AddCase(3, yes);
    new IrBuilder(dynamic).Br(join);
    var j = new IrBuilder(join);
    var flag = j.Phi(IrType.I1);
    flag.AddIncoming(IrBuilder.ConstBool(true), entry);
    flag.AddIncoming(fn.Parameters[1], dynamic);
    j.CondBr(flag, yes, no);
    var y = new IrBuilder(yes);
    var result = y.Phi(IrType.I32);
    result.AddIncoming(IrBuilder.ConstI32(7), entry);
    result.AddIncoming(IrBuilder.ConstI32(9), join);
    y.Ret(result);
    new IrBuilder(no).Ret(IrBuilder.ConstI32(11));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    SimplifyCfg.Run(fn);

    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      var rewritten = (IrSwitch)entry.Terminator!;
      Assert.That(rewritten.TargetFor(1), Is.SameAs(rewritten.TargetFor(2)));
      Assert.That(rewritten.TargetFor(1), Is.Not.SameAs(rewritten.TargetFor(3)));
      Assert.That(rewritten.TargetFor(1).Successors.Single(), Is.SameAs(yes));
      Assert.That(rewritten.DefaultTarget.Terminator, Is.InstanceOf<IrCondBr>());
      Assert.That(yes.Phis.Single().IncomingBlocks, Has.Count.EqualTo(3));
    });
  }

  [TestCase(10L, 0L, 5L)]
  [TestCase(-2147483648L, -1L, -1073741824L)]
  public void Run_GivenPotentialDivisionTrap_ThenItStillExecutesOnItsOriginalEdge(
      long numerator, long badDivisor, long expectedQuotient) {
    var fn = new IrFunction("f", IrType.I32, [new IrArgument(IrType.I1, 0, "c")]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    new IrBuilder(entry).CondBr(fn.Parameters[0], join, left);
    new IrBuilder(left).Br(join);
    var j = new IrBuilder(join);
    var divisor = j.Phi(IrType.I32);
    divisor.AddIncoming(IrBuilder.ConstI32(badDivisor), entry);
    divisor.AddIncoming(IrBuilder.ConstI32(2), left);
    var quotient = j.SDiv(IrBuilder.ConstI32(numerator), divisor);
    j.CondBr(j.Cmp(IrCmpPred.Eq, divisor, IrBuilder.ConstI32(badDivisor)), yes, no);
    new IrBuilder(yes).Ret(quotient);
    new IrBuilder(no).Ret(quotient);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    SimplifyCfg.Run(fn);

    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      var branch = (IrCondBr)entry.Terminator!;
      var divide = fn.AllInstructions.OfType<IrBinary>().Single();
      Assert.That(divide.Op, Is.EqualTo(IrBinaryOp.SDiv));
      Assert.That(divide.Parent, Is.SameAs(branch.IfTrue));
      Assert.That(IrPrinter.Print(fn), Does.Contain($"ret i32 {expectedQuotient}"));
    });
  }
}
