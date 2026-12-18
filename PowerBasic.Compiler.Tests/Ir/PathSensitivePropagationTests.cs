using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PathSensitivePropagationTests {

  private static IrConstantInt I16(int value) => new(IrType.I16, value);

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void Guard_GivenSeparatePhiContexts_ThenEachProvenOutcomeIsConstant(bool arithmetic, bool unknown) {
    var choose = new IrArgument(IrType.I1, 0, "choose");
    var input = new IrArgument(IrType.I16, 1, "input");
    var fn = new IrFunction("f", IrType.I16, [choose, input]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    entry.Append(new IrCondBr(choose, left, right));
    left.Append(new IrBr(join));
    right.Append(new IrBr(join));
    var x = join.AppendPhi(new IrPhi(IrType.I16));
    x.AddIncoming(I16(5), left);
    x.AddIncoming(unknown ? input : I16(100), right);
    IrValue lhs = x;
    if (arithmetic) {
      var y = join.AppendPhi(new IrPhi(IrType.I16));
      y.AddIncoming(I16(4), left);
      y.AddIncoming(I16(99), right);
      lhs = join.Append(new IrBinary(IrBinaryOp.Sub, x, y));
    }
    var cmp = join.Append(new IrCmp(arithmetic ? IrCmpPred.Eq : IrCmpPred.Slt, lhs, I16(arithmetic ? 1 : 50)));
    join.Append(new IrCondBr(cmp, yes, no));
    yes.Append(new IrRet(I16(11)));
    no.Append(new IrRet(I16(22)));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(BasicBlockVersioning.Run(fn), Is.EqualTo(1));
    var trueVersion = fn.Blocks.Single(block => block.Label == "bbv.t.join");
    Assert.That(((IrCondBr)trueVersion.Terminator!).Condition, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrConstantInt)((IrCondBr)trueVersion.Terminator!).Condition).IsZero, Is.False);
    if (unknown) {
      Assert.That(join.Parent, Is.SameAs(fn));
      Assert.That(((IrCondBr)join.Terminator!).Condition, Is.SameAs(cmp));
      Assert.That(join.Predecessors, Is.EqualTo(new[] { right }));
    } else {
      var falseVersion = fn.Blocks.Single(block => block.Label == "bbv.f.join");
      Assert.That(((IrCondBr)falseVersion.Terminator!).Condition, Is.TypeOf<IrConstantInt>());
      Assert.That(((IrConstantInt)((IrCondBr)falseVersion.Terminator!).Condition).IsZero, Is.EqualTo(!arithmetic));
      Assert.That(join.Parent, Is.Null);
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    SimplifyCfg.Run(fn);
    Dce.Run(fn);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(fn.AllInstructions.OfType<IrCmp>().Count(), Is.EqualTo(unknown ? 1 : 0));
  }

  [TestCase(1, true)]
  [TestCase(4, false)]
  public void Guard_GivenAPathPhiAndForwardChain_ThenTheRegionBudgetIsRespected(int bridges, bool versioned) {
    var choose = new IrArgument(IrType.I1, 0, "choose");
    var fn = new IrFunction("f", IrType.I16, [choose]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    entry.Append(new IrCondBr(choose, left, right));
    left.Append(new IrBr(join));
    right.Append(new IrBr(join));
    var x = join.AppendPhi(new IrPhi(IrType.I16));
    x.AddIncoming(I16(5), left);
    x.AddIncoming(I16(100), right);
    var tail = join;
    for (var i = 0; i < bridges; ++i) {
      var next = fn.CreateBlock("bridge" + i);
      tail.Append(new IrBr(next));
      tail = next;
    }
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    var cmp = tail.Append(new IrCmp(IrCmpPred.Slt, x, I16(50)));
    tail.Append(new IrCondBr(cmp, yes, no));
    yes.Append(new IrRet(I16(11)));
    no.Append(new IrRet(I16(22)));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(BasicBlockVersioning.Run(fn), Is.EqualTo(versioned ? 1 : 0));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Guard_GivenLoopHeaderPhi_ThenTheInitialEdgeIsNotMistakenForEveryIteration() {
    var choose = new IrArgument(IrType.I1, 0, "choose");
    var fn = new IrFunction("f", IrType.I16, [choose]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var header = fn.CreateBlock("header");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrCondBr(choose, left, right));
    left.Append(new IrBr(header));
    right.Append(new IrBr(header));
    var x = header.AppendPhi(new IrPhi(IrType.I16));
    x.AddIncoming(I16(5), left);
    x.AddIncoming(I16(100), right);
    x.AddIncoming(I16(100), latch);
    var cmp = header.Append(new IrCmp(IrCmpPred.Slt, x, I16(50)));
    header.Append(new IrCondBr(cmp, latch, exit));
    latch.Append(new IrBr(header));
    exit.Append(new IrRet(x));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(BasicBlockVersioning.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(2, false, false, true)]
  [TestCase(2, true, false, false)]
  [TestCase(2, false, true, false)]
  [TestCase(3, false, false, false)]
  public void RangeFold_GivenSuccessiveMerges_ThenEveryContextMustAgree(
      int merges, bool unknown, bool disagree, bool folded) {
    var a = new IrArgument(IrType.I1, 0, "a");
    var b = new IrArgument(IrType.I1, 1, "b");
    var c = new IrArgument(IrType.I1, 2, "c");
    var input = new IrArgument(IrType.I16, 3, "input");
    IrArgument[] choices = [a, b, c];
    var fn = new IrFunction("f", IrType.I16, [a, b, c, input]);
    var tail = fn.CreateBlock("entry");
    IrValue x = I16(1);
    IrValue y = I16(0);
    for (var i = 0; i < merges; ++i) {
      var left = fn.CreateBlock("left" + i);
      var right = fn.CreateBlock("right" + i);
      var join = fn.CreateBlock("join" + i);
      tail.Append(new IrCondBr(choices[i], left, right));
      var lx = left.Append(new IrBinary(IrBinaryOp.Add, x, I16(10)));
      var ly = left.Append(new IrBinary(IrBinaryOp.Add, y, I16(10)));
      left.Append(new IrBr(join));
      var rx = right.Append(new IrBinary(IrBinaryOp.Add, x, I16(20)));
      var ry = right.Append(new IrBinary(IrBinaryOp.Add, y, I16(disagree && i == merges - 1 ? 21 : 20)));
      right.Append(new IrBr(join));
      var px = join.AppendPhi(new IrPhi(IrType.I16));
      px.AddIncoming(lx, left);
      px.AddIncoming(rx, right);
      var py = join.AppendPhi(new IrPhi(IrType.I16));
      py.AddIncoming(ly, left);
      py.AddIncoming(unknown && i == merges - 1 ? input : ry, right);
      x = px;
      y = py;
      tail = join;
    }
    var difference = tail.Append(new IrBinary(IrBinaryOp.Sub, x, y));
    var cmp = tail.Append(new IrCmp(IrCmpPred.Eq, difference, I16(1)));
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    var branch = tail.Append(new IrCondBr(cmp, yes, no));
    yes.Append(new IrRet(I16(11)));
    no.Append(new IrRet(I16(22)));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(RangeCheckElim.Run(fn), Is.EqualTo(folded ? 1 : 0));
    if (folded)
      Assert.That(branch.Condition, Is.TypeOf<IrConstantInt>());
    else
      Assert.That(branch.Condition, Is.SameAs(cmp));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false, true)]
  [TestCase(true, false)]
  public void RangeFold_GivenLocalDiamondInLoop_ThenLoopCarriedStateIsNotAssumedConstant(
      bool dependsOnCounter, bool folded) {
    var choose = new IrArgument(IrType.I1, 0, "choose");
    var repeat = new IrArgument(IrType.I1, 1, "repeat");
    var fn = new IrFunction("f", IrType.I16, [choose, repeat]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(I16(0), entry);
    header.Append(new IrCondBr(choose, left, right));
    left.Append(new IrBr(join));
    right.Append(new IrBr(join));
    var x = join.AppendPhi(new IrPhi(IrType.I16));
    x.AddIncoming(I16(5), left);
    x.AddIncoming(I16(100), right);
    var y = join.AppendPhi(new IrPhi(IrType.I16));
    y.AddIncoming(I16(4), left);
    y.AddIncoming(I16(99), right);
    var difference = join.Append(new IrBinary(IrBinaryOp.Sub, x, y));
    var cmp = join.Append(new IrCmp(IrCmpPred.Eq, difference, dependsOnCounter ? counter : I16(1)));
    var branch = join.Append(new IrCondBr(cmp, yes, no));
    yes.Append(new IrBr(latch));
    no.Append(new IrBr(latch));
    var next = latch.Append(new IrBinary(IrBinaryOp.Add, counter, I16(1)));
    counter.AddIncoming(next, latch);
    latch.Append(new IrCondBr(repeat, header, exit));
    exit.Append(new IrRet(counter));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(RangeCheckElim.Run(fn), Is.EqualTo(folded ? 1 : 0));
    if (folded)
      Assert.That(branch.Condition, Is.TypeOf<IrConstantInt>());
    else
      Assert.That(branch.Condition, Is.SameAs(cmp));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void RangeFold_GivenAnEdgePredicate_ThenThePhiUsesItsRefinedArgumentRange() {
    var input = new IrArgument(IrType.I16, 0, "input");
    var fn = new IrFunction("f", IrType.I16, [input]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    var guard = entry.Append(new IrCmp(IrCmpPred.Slt, input, I16(10)));
    entry.Append(new IrCondBr(guard, left, right));
    left.Append(new IrBr(join));
    right.Append(new IrBr(join));
    var x = join.AppendPhi(new IrPhi(IrType.I16));
    x.AddIncoming(input, left);
    x.AddIncoming(I16(100), right);
    var y = join.AppendPhi(new IrPhi(IrType.I16));
    y.AddIncoming(I16(10), left);
    y.AddIncoming(I16(101), right);
    var cmp = join.Append(new IrCmp(IrCmpPred.Slt, x, y));
    var branch = join.Append(new IrCondBr(cmp, yes, no));
    yes.Append(new IrRet(I16(11)));
    no.Append(new IrRet(I16(22)));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(RangeCheckElim.Run(fn), Is.EqualTo(1));
    Assert.That(branch.Condition, Is.TypeOf<IrConstantInt>());
    Assert.That(((IrConstantInt)branch.Condition).IsZero, Is.False);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void RangeFold_GivenWrappingOrUnsignedSignBit_ThenItDoesNotProveSignedOrdering(bool unsigned) {
    var type = unsigned ? IrType.U16 : IrType.I16;
    var choose = new IrArgument(IrType.I1, 0, "choose");
    var fn = new IrFunction("f", IrType.I16, [choose]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var join = fn.CreateBlock("join");
    var yes = fn.CreateBlock("yes");
    var no = fn.CreateBlock("no");
    entry.Append(new IrCondBr(choose, left, right));
    left.Append(new IrBr(join));
    right.Append(new IrBr(join));
    var x = join.AppendPhi(new IrPhi(type));
    x.AddIncoming(new IrConstantInt(type, 32767), left);
    x.AddIncoming(new IrConstantInt(type, 1), right);
    var sum = join.Append(new IrBinary(IrBinaryOp.Add, x, new IrConstantInt(type, 1)));
    var cmp = join.Append(new IrCmp(IrCmpPred.Slt, sum, new IrConstantInt(type, 0)));
    var branch = join.Append(new IrCondBr(cmp, yes, no));
    yes.Append(new IrRet(I16(11)));
    no.Append(new IrRet(I16(22)));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    // In the unsigned case the existing joined domain interprets the storage as unsigned;
    // exercise the new path specialization directly, which must not use that interpretation.
    if (unsigned)
      Assert.That(BasicBlockVersioning.Run(fn), Is.Zero);
    else {
      Assert.That(RangeCheckElim.Run(fn), Is.Zero);
      Assert.That(branch.Condition, Is.SameAs(cmp));
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
