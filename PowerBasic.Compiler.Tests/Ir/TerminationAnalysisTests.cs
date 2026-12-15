using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class TerminationAnalysisTests {

  [TestCase(0, 10, 1, true)]
  [TestCase(10, 10, 1, true)]
  [TestCase(0, 10, 0, false)]
  [TestCase(32766, 32767, 2, false)]
  public void CountedLoop_GivenFiniteOrCyclingCounter_ThenOnlyFiniteCountIsProven(
      int start, int limit, int step, bool terminates) {
    var module = new IrModule("t");
    var fn = module.AddFunction(new IrFunction("Count", IrType.Void));
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.Append(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, start), entry);
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, limit)));
    header.Append(new IrCondBr(test, body, exit));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter,
      new IrConstantInt(IrType.I16, step)));
    counter.AddIncoming(next, body);
    body.Append(new IrBr(header));
    exit.Append(new IrRet());

    var summary = FunctionSummaries.Compute(module).For(fn);
    Assert.That(summary.MustTerminate, Is.EqualTo(terminates));
    Assert.That(summary.CanDiscard, Is.EqualTo(terminates));
  }

  [Test]
  public void DeadCall_GivenPureSpinAndItsWrapper_ThenNeitherCallDisappears() {
    var module = new IrModule("t");
    var spin = module.AddFunction(new IrFunction("Spin", IrType.Void));
    var entry = spin.CreateBlock("entry");
    var loop = spin.CreateBlock("loop");
    entry.Append(new IrBr(loop));
    loop.Append(new IrBr(loop));
    var wrapper = module.AddFunction(new IrFunction("Wrapper", IrType.Void));
    var wrapperEntry = wrapper.CreateBlock("entry");
    var inner = wrapperEntry.Append(new IrCall(IrType.Void, spin, []));
    wrapperEntry.Append(new IrRet());
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var mainEntry = main.CreateBlock("entry");
    var outer = mainEntry.Append(new IrCall(IrType.Void, wrapper, []));
    mainEntry.Append(new IrRet());

    var summaries = FunctionSummaries.Compute(module);
    Assert.That(summaries.For(spin).IsPure, Is.True);
    Assert.That(summaries.For(spin).MustTerminate, Is.False);
    Assert.That(summaries.For(wrapper).MustTerminate, Is.False);
    Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.Zero);
    Assert.That(inner.Parent, Is.Not.Null);
    Assert.That(outer.Parent, Is.Not.Null);
  }

  [TestCase(true, false, true)]
  [TestCase(false, false, false)]
  [TestCase(true, true, false)]
  public void Recursion_GivenGuardedOrUnrestrictedStep_ThenOnlyGuardedDecreaseIsProven(
      bool decreases, bool alsoOnBasePath, bool terminates) {
    var module = new IrModule("t");
    var n = new IrArgument(IrType.I16, 0);
    var fn = module.AddFunction(new IrFunction("Recur", IrType.Void, [n]));
    var entry = fn.CreateBlock("entry");
    var recur = fn.CreateBlock("recur");
    var exit = fn.CreateBlock("exit");
    var test = entry.Append(new IrCmp(IrCmpPred.Sgt, n, new IrConstantInt(IrType.I16, 0)));
    entry.Append(new IrCondBr(test, recur, exit));
    var next = recur.Append(new IrBinary(decreases ? IrBinaryOp.Sub : IrBinaryOp.Add, n,
      new IrConstantInt(IrType.I16, 1)));
    recur.Append(new IrCall(IrType.Void, fn, [next]));
    recur.Append(new IrRet());
    if (alsoOnBasePath)
      exit.Append(new IrCall(IrType.Void, fn, [n]));
    exit.Append(new IrRet());

    Assert.That(FunctionSummaries.Compute(module).For(fn).MustTerminate, Is.EqualTo(terminates));
  }

  [Test]
  public void Recursion_GivenMutualCalls_ThenNeitherIsProven() {
    var module = new IrModule("t");
    var a = module.AddFunction(new IrFunction("A", IrType.Void));
    var b = module.AddFunction(new IrFunction("B", IrType.Void));
    var ae = a.CreateBlock("entry");
    var be = b.CreateBlock("entry");
    ae.Append(new IrCall(IrType.Void, b, []));
    ae.Append(new IrRet());
    be.Append(new IrCall(IrType.Void, a, []));
    be.Append(new IrRet());
    var summaries = FunctionSummaries.Compute(module);
    Assert.That(summaries.For(a).MustTerminate, Is.False);
    Assert.That(summaries.For(b).MustTerminate, Is.False);
    Assert.That(FunctionSummaries.RemoveDeadPureCalls(module), Is.Zero);
  }

  [Test]
  public void Summary_GivenOpaqueExternal_ThenNoReturnProofIsInferred() {
    var module = new IrModule("t");
    var external = module.AddFunction(new IrFunction("unknown_external", IrType.Void));
    var fn = module.AddFunction(new IrFunction("Caller", IrType.Void));
    var entry = fn.CreateBlock("entry");
    entry.Append(new IrCall(IrType.Void, external, []));
    entry.Append(new IrRet());

    var summaries = FunctionSummaries.Compute(module);
    Assert.That(summaries.For(external).MustTerminate, Is.False);
    Assert.That(summaries.For(fn).MustTerminate, Is.False);
  }

  [Test]
  public void Summary_GivenReturningCallee_ThenCallerAlsoTerminates() {
    var module = new IrModule("t");
    var caller = module.AddFunction(new IrFunction("Caller", IrType.Void));
    var callee = module.AddFunction(new IrFunction("Callee", IrType.Void));
    callee.CreateBlock("entry").Append(new IrRet());
    var entry = caller.CreateBlock("entry");
    entry.Append(new IrCall(IrType.Void, callee, []));
    entry.Append(new IrRet());
    var summaries = FunctionSummaries.Compute(module);
    Assert.That(summaries.For(callee).MustTerminate, Is.True);
    Assert.That(summaries.For(caller).MustTerminate, Is.True);
  }
}
