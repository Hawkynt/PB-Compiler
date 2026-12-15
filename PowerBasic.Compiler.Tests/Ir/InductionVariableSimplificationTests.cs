using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class InductionVariableSimplificationTests {

  private sealed record LoopFixture(
    IrFunction Fn,
    IrArgument Sink,
    IrBasicBlock Entry,
    IrBasicBlock Header,
    IrBasicBlock Body,
    IrBasicBlock Latch,
    IrBasicBlock Exit,
    IrPhi Counter,
    IrBinary NextCounter);

  private static LoopFixture CreateLoop(long start = 0, long limit = 8, long step = 1) {
    var sink = new IrArgument(IrType.Ptr, 0, "sink");
    var fn = new IrFunction("f", IrType.Void, [sink]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");

    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16) { Name = "i" });
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, limit)));
    header.Append(new IrCondBr(test, body, exit));
    body.Append(new IrBr(latch));
    var nextCounter = latch.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, step)));
    latch.Append(new IrBr(header));
    exit.Append(new IrRet());

    counter.AddIncoming(new IrConstantInt(IrType.I16, start), entry);
    counter.AddIncoming(nextCounter, latch);

    return new(fn, sink, entry, header, body, latch, exit, counter, nextCounter);
  }

  [Test]
  public void Run_GivenAffineDerivedValue_ThenCarriesValueWithOneLatchAdd() {
    var loop = CreateLoop();
    var scaled = new IrBinary(IrBinaryOp.Mul, loop.Counter, new IrConstantInt(IrType.I16, 2));
    loop.Body.InsertBefore(scaled, loop.Body.Terminator!);
    var derived = new IrBinary(IrBinaryOp.Add, scaled, new IrConstantInt(IrType.I16, 3)) { Name = "j" };
    loop.Body.InsertBefore(derived, loop.Body.Terminator!);
    var store = new IrStore(derived, loop.Sink);
    loop.Body.InsertBefore(store, loop.Body.Terminator!);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.EqualTo(1));

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    var iv = loop.Header.Phis.Single(phi => !ReferenceEquals(phi, loop.Counter));
    Assert.That(store.Value, Is.SameAs(iv));
    Assert.That(((IrConstantInt)iv.IncomingFrom(loop.Entry)!).Value, Is.EqualTo(3));
    var next = iv.IncomingFrom(loop.Latch) as IrBinary;
    Assert.That(next, Is.Not.Null);
    Assert.That(next!.Op, Is.EqualTo(IrBinaryOp.Add));
    Assert.That(next.Lhs, Is.SameAs(iv));
    Assert.That(((IrConstantInt)next.Rhs).Value, Is.EqualTo(2));
    Assert.That(derived.Parent, Is.Null);

    Dce.Run(loop.Fn);
    Assert.That(scaled.Parent, Is.Null, "the per-iteration multiply becomes dead");
  }

  [Test]
  public void Run_GivenAffineValuesThatWrap_ThenUsesModuloTypeArithmetic() {
    var loop = CreateLoop(start: 10_000, limit: 10_300, step: 100);
    var scaled = new IrBinary(IrBinaryOp.Mul, loop.Counter, new IrConstantInt(IrType.I16, 4));
    loop.Body.InsertBefore(scaled, loop.Body.Terminator!);
    var derived = new IrBinary(IrBinaryOp.Add, scaled, new IrConstantInt(IrType.I16, 30_000));
    loop.Body.InsertBefore(derived, loop.Body.Terminator!);
    loop.Body.InsertBefore(new IrStore(derived, loop.Sink), loop.Body.Terminator!);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.EqualTo(1));

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    var iv = loop.Header.Phis.Single(phi => !ReferenceEquals(phi, loop.Counter));
    Assert.That(((IrConstantInt)iv.IncomingFrom(loop.Entry)!).Value, Is.EqualTo(4_464),
      "4*10000+30000 wraps to 4464 in i16");
    var next = (IrBinary)iv.IncomingFrom(loop.Latch)!;
    Assert.That(((IrConstantInt)next.Rhs).Value, Is.EqualTo(400));
  }

  [Test]
  public void Run_GivenNonAffineCounterProduct_ThenDeclines() {
    var loop = CreateLoop();
    var square = new IrBinary(IrBinaryOp.Mul, loop.Counter, loop.Counter);
    loop.Body.InsertBefore(square, loop.Body.Terminator!);
    loop.Body.InsertBefore(new IrStore(square, loop.Sink), loop.Body.Terminator!);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.Zero);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(square.Parent, Is.SameAs(loop.Body));
    Assert.That(loop.Header.Phis.Count(), Is.EqualTo(1));
  }

  [Test]
  public void Run_GivenCheapOffsetOnly_ThenDoesNotAddLoopCarriedState() {
    var loop = CreateLoop();
    var offset = new IrBinary(IrBinaryOp.Add, loop.Counter, new IrConstantInt(IrType.I16, 3));
    loop.Body.InsertBefore(offset, loop.Body.Terminator!);
    loop.Body.InsertBefore(new IrStore(offset, loop.Sink), loop.Body.Terminator!);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.Zero);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(loop.Header.Phis.Count(), Is.EqualTo(1));
  }

  [Test]
  public void Run_GivenAffineValueOnPhiEdge_ThenDeclinesEdgeRewrite() {
    var loop = CreateLoop();
    var carried = loop.Header.AppendPhi(new IrPhi(IrType.I16) { Name = "carried" });
    var twice = new IrBinary(IrBinaryOp.Mul, loop.Counter, new IrConstantInt(IrType.I16, 2));
    loop.Latch.InsertBefore(twice, loop.NextCounter);
    carried.AddIncoming(new IrConstantInt(IrType.I16, 0), loop.Entry);
    carried.AddIncoming(twice, loop.Latch);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.Zero);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(twice.Parent, Is.SameAs(loop.Latch));
    Assert.That(carried.IncomingFrom(loop.Latch), Is.SameAs(twice));
  }

  [Test]
  public void Run_GivenRuntimeStartStepAndScale_ThenInitialValueAndDeltaAreHoisted() {
    var loop = CreateLoop();
    var start = loop.Fn.AddParameter(new IrArgument(IrType.I16, 1, "start"));
    var step = loop.Fn.AddParameter(new IrArgument(IrType.I16, 2, "step"));
    var scale = loop.Fn.AddParameter(new IrArgument(IrType.I16, 3, "scale"));
    loop.Counter.RemoveIncoming(loop.Entry);
    loop.Counter.AddIncoming(start, loop.Entry);
    loop.NextCounter.SetOperand(1, step);
    var root = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.Mul, loop.Counter, scale), loop.Body.Terminator!);
    var store = loop.Body.InsertBefore(new IrStore(root, loop.Sink), loop.Body.Terminator!);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    var iv = loop.Header.Phis.Single(phi => !ReferenceEquals(phi, loop.Counter));
    var initial = (IrBinary)iv.IncomingFrom(loop.Entry)!;
    var advance = (IrBinary)iv.IncomingFrom(loop.Latch)!;
    var delta = (IrBinary)advance.Rhs;
    Assert.Multiple(() => {
      Assert.That(store.Value, Is.SameAs(iv));
      Assert.That(initial.Op, Is.EqualTo(IrBinaryOp.Mul));
      Assert.That(initial.Operands, Is.EqualTo(new IrValue[] { start, scale }));
      Assert.That(delta.Op, Is.EqualTo(IrBinaryOp.Mul));
      Assert.That(delta.Operands, Is.EqualTo(new IrValue[] { step, scale }));
      Assert.That(delta.Parent, Is.SameAs(loop.Entry));
      Assert.That(root.Parent, Is.Null);
    });
  }

  [Test]
  public void Run_GivenRuntimeStepDispatch_ThenSimplifiesUniqueCounterRecurrence() {
    var loop = CreateLoop();
    var step = loop.Fn.AddParameter(new IrArgument(IrType.I16, 1, "step"));
    loop.NextCounter.SetOperand(1, step);
    var positive = loop.Fn.CreateBlock("positive");
    var negative = loop.Fn.CreateBlock("negative");
    var branch = (IrCondBr)loop.Header.Terminator!;
    var oldTest = (IrCmp)branch.Condition;
    var sign = loop.Header.InsertBefore(new IrCmp(IrCmpPred.Sge, step,
      new IrConstantInt(IrType.I16, 0)), branch);
    branch.SetOperand(0, sign);
    branch.IfTrue = positive;
    branch.IfFalse = negative;
    oldTest.EraseFromParent();
    var upper = positive.Append(new IrCmp(IrCmpPred.Slt, loop.Counter,
      new IrConstantInt(IrType.I16, 8)));
    positive.Append(new IrCondBr(upper, loop.Body, loop.Exit));
    var lower = negative.Append(new IrCmp(IrCmpPred.Sgt, loop.Counter,
      new IrConstantInt(IrType.I16, -8)));
    negative.Append(new IrCondBr(lower, loop.Body, loop.Exit));
    var scaled = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.Mul, loop.Counter,
      new IrConstantInt(IrType.I16, 3)), loop.Body.Terminator!);
    var store = loop.Body.InsertBefore(new IrStore(scaled, loop.Sink), loop.Body.Terminator!);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(store.Value, Is.TypeOf<IrPhi>());
    Assert.That(scaled.Parent, Is.Null);
  }

  [Test]
  public void Run_GivenProvenNonWrappingWidenedCounter_ThenCarriesWideValue() {
    var loop = CreateLoop(start: 2, limit: 32, step: 3);
    var widened = loop.Body.InsertBefore(new IrCast(IrCastOp.SExt, loop.Counter, IrType.I32),
      loop.Body.Terminator!);
    var root = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.Mul, widened,
      new IrConstantInt(IrType.I32, 3)), loop.Body.Terminator!);
    var store = loop.Body.InsertBefore(new IrStore(root, loop.Sink), loop.Body.Terminator!);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    var iv = (IrPhi)store.Value;
    Assert.Multiple(() => {
      Assert.That(iv.Type, Is.EqualTo(IrType.I32));
      Assert.That(((IrConstantInt)iv.IncomingFrom(loop.Entry)!).Value, Is.EqualTo(6));
      Assert.That(((IrConstantInt)((IrBinary)iv.IncomingFrom(loop.Latch)!).Rhs).Value, Is.EqualTo(9));
    });
  }

  [Test]
  public void Run_GivenUnprovedWidening_ThenDeclinesRatherThanAssumingNoWrap() {
    var loop = CreateLoop();
    var start = loop.Fn.AddParameter(new IrArgument(IrType.I16, 1, "start"));
    loop.Counter.RemoveIncoming(loop.Entry);
    loop.Counter.AddIncoming(start, loop.Entry);
    var widened = loop.Body.InsertBefore(new IrCast(IrCastOp.SExt, loop.Counter, IrType.I32),
      loop.Body.Terminator!);
    var root = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.Mul, widened,
      new IrConstantInt(IrType.I32, 3)), loop.Body.Terminator!);
    loop.Body.InsertBefore(new IrStore(root, loop.Sink), loop.Body.Terminator!);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(root.Parent, Is.SameAs(loop.Body));
  }

  [Test]
  public void Run_GivenWidenedArrayOffset_ThenPreservesCounterIndexedAddress() {
    var loop = CreateLoop(limit: 100);
    var widened = loop.Body.InsertBefore(new IrCast(IrCastOp.SExt, loop.Counter, IrType.I32),
      loop.Body.Terminator!);
    var offset = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.Mul, widened,
      new IrConstantInt(IrType.I32, 2)), loop.Body.Terminator!);
    var address = loop.Body.InsertBefore(new IrGep(loop.Sink, offset), loop.Body.Terminator!);
    loop.Body.InsertBefore(new IrStore(loop.Counter, address), loop.Body.Terminator!);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(address.ByteOffset, Is.SameAs(offset));
    Assert.That(loop.Header.Phis.Count(), Is.EqualTo(1));
  }

  [Test]
  public void Run_GivenWideProductFeedingHighWordExtraction_ThenPreservesSelectionIdiom() {
    var loop = CreateLoop(limit: 100);
    var widened = loop.Body.InsertBefore(new IrCast(IrCastOp.SExt, loop.Counter, IrType.I32),
      loop.Body.Terminator!);
    var product = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.Mul, widened,
      new IrConstantInt(IrType.I32, -21845)), loop.Body.Terminator!);
    var high = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.AShr, product,
      new IrConstantInt(IrType.I32, 16)), loop.Body.Terminator!);
    var result = loop.Body.InsertBefore(new IrCast(IrCastOp.Trunc, high, IrType.I16),
      loop.Body.Terminator!);
    loop.Body.InsertBefore(new IrStore(result, loop.Sink), loop.Body.Terminator!);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.Zero);
    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(high.Lhs, Is.SameAs(product));
    Assert.That(loop.Header.Phis.Count(), Is.EqualTo(1));
  }

  [Test]
  public void StandardPipeline_GivenLongAffineLoop_ThenRunsO0062AndKeepsIrValid() {
    var loop = CreateLoop(limit: 32);
    var scaled = new IrBinary(IrBinaryOp.Mul, loop.Counter, new IrConstantInt(IrType.I16, 3));
    loop.Body.InsertBefore(scaled, loop.Body.Terminator!);
    var derived = new IrBinary(IrBinaryOp.Add, scaled, new IrConstantInt(IrType.I16, 7));
    loop.Body.InsertBefore(derived, loop.Body.Terminator!);
    var store = new IrStore(derived, loop.Sink);
    loop.Body.InsertBefore(store, loop.Body.Terminator!);

    var passes = IrMiddleEndPipeline.Standard(includeModulePasses: false);
    passes.VerifyEachPass = true;
    passes.RunToFixpoint(loop.Fn);

    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    var iv = loop.Header.Phis.Single(phi => !ReferenceEquals(phi, loop.Counter));
    Assert.That(store.Value, Is.SameAs(iv));
    Assert.That(((IrConstantInt)iv.IncomingFrom(loop.Entry)!).Value, Is.EqualTo(7));
    Assert.That(loop.Fn.AllInstructions.OfType<IrBinary>().Any(binary => binary.Op == IrBinaryOp.Mul), Is.False,
      "the standard pipeline must reach O0062 and remove the per-iteration constant multiply");
  }

  [Test]
  public void Run_GivenConstantLoopWithRuntimeBase_ThenRemovesTheMultiply() {
    var loop = CreateLoop();
    var basis = loop.Entry.InsertBefore(new IrLoad(IrType.I16, loop.Sink), loop.Entry.Terminator!);
    var scaled = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.Mul, loop.Counter,
      new IrConstantInt(IrType.I16, 6)), loop.Body.Terminator!);
    var derived = loop.Body.InsertBefore(new IrBinary(IrBinaryOp.Add, basis, scaled), loop.Body.Terminator!);
    var store = loop.Body.InsertBefore(new IrStore(derived, loop.Sink), loop.Body.Terminator!);

    Assert.That(InductionVariableSimplification.Run(loop.Fn), Is.GreaterThan(0));
    Assert.That(IrVerifier.Verify(loop.Fn), Is.Empty);
    Assert.That(scaled.Parent, Is.Null);
    Assert.That(loop.Fn.AllInstructions.OfType<IrBinary>().Any(binary => binary.Op == IrBinaryOp.Mul), Is.False);
  }
}
