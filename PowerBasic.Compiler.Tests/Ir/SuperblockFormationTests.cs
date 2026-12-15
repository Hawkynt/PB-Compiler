using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class SuperblockFormationTests {

  [Test]
  public void Trace_GivenSideEntryAndExitPhis_ThenOnlySelectedEdgeUsesTheCopy() {
    var (fn, hot, cold, join, payload, exitPhi) = Diamond();
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    Assert.That(SuperblockFormation.Run(fn), Is.EqualTo(1));
    var copy = ((IrBr)hot.Terminator!).Target;
    var copiedPayload = copy.Instructions.OfType<IrBinary>().Single();
    Assert.Multiple(() => {
      Assert.That(copy, Is.Not.SameAs(join));
      Assert.That(copy.Predecessors, Is.EqualTo(new[] { hot }));
      Assert.That(((IrBr)cold.Terminator!).Target, Is.SameAs(join));
      Assert.That(join.Phis.Single().IncomingBlocks, Is.EqualTo(new[] { cold }));
      Assert.That(copy.Phis.Single().IncomingBlocks, Is.EqualTo(new[] { hot }));
      Assert.That(((IrConstantInt)copy.Phis.Single().IncomingFrom(hot)!).Value, Is.EqualTo(10));
      Assert.That(((IrConstantInt)join.Phis.Single().IncomingFrom(cold)!).Value, Is.EqualTo(20));
      Assert.That(exitPhi.IncomingFrom(join), Is.SameAs(payload));
      Assert.That(exitPhi.IncomingFrom(copy), Is.SameAs(copiedPayload));
      Assert.That(copiedPayload.Lhs, Is.SameAs(copy.Phis.Single()));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(SuperblockFormation.Run(fn), Is.Zero);
    });
  }

  [Test]
  public void SpeedPolicy_GivenAnIsolatedJoin_ThenItRemainsShared() {
    var (fn, hot, cold, join, _, _) = Diamond();
    var blocks = fn.Blocks.ToArray();

    Assert.That(SuperblockFormation.RunForSpeed(fn), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(fn.Blocks, Is.EqualTo(blocks));
      Assert.That(((IrBr)hot.Terminator!).Target, Is.SameAs(join));
      Assert.That(((IrBr)cold.Terminator!).Target, Is.SameAs(join));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Trace_GivenTwoConsecutiveJoins_ThenBothCopiedBlocksHaveSingleEntries() {
    var x = new IrArgument(IrType.I16, 0, "x");
    var fn = new IrFunction("f", IrType.I16, [x]);
    var entry = fn.CreateBlock("entry");
    var hot = fn.CreateBlock("hot");
    var split = fn.CreateBlock("split");
    var cold = fn.CreateBlock("cold");
    var other = fn.CreateBlock("other");
    var join = fn.CreateBlock("join");
    var tail = fn.CreateBlock("tail");
    var condition = entry.Append(new IrCmp(IrCmpPred.Eq, x, new IrConstantInt(IrType.I16, 0)));
    entry.Append(new IrCondBr(condition, hot, split));
    hot.Append(new IrBr(join));
    split.Append(new IrCondBr(condition, cold, other));
    cold.Append(new IrBr(join));
    other.Append(new IrBr(tail));
    var first = join.AppendPhi(new IrPhi(IrType.I16));
    first.AddIncoming(new IrConstantInt(IrType.I16, 1), hot);
    first.AddIncoming(new IrConstantInt(IrType.I16, 2), cold);
    join.Append(new IrBr(tail));
    var second = tail.AppendPhi(new IrPhi(IrType.I16));
    second.AddIncoming(first, join);
    second.AddIncoming(new IrConstantInt(IrType.I16, 3), other);
    tail.Append(new IrRet(second));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(SuperblockFormation.RunForSpeed(fn), Is.EqualTo(1));
    var copy = ((IrBr)hot.Terminator!).Target;
    var tailCopy = ((IrBr)copy.Terminator!).Target;
    Assert.Multiple(() => {
      Assert.That(copy.Predecessors, Is.EqualTo(new[] { hot }));
      Assert.That(tailCopy.Predecessors, Is.EqualTo(new[] { copy }));
      Assert.That(tailCopy.Phis.Single().IncomingFrom(copy), Is.SameAs(copy.Phis.Single()));
      Assert.That(second.IncomingFrom(join), Is.SameAs(first));
      Assert.That(((IrBr)other.Terminator!).Target, Is.SameAs(tail));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(14, 0)]
  [TestCase(13, 1)]
  [TestCase(0, 1)]
  public void Trace_GivenInstructionBudget_ThenGrowthIsBounded(int extra, int expected) {
    var (fn, _, _, _, _, _) = Diamond(extra);
    var before = fn.AllInstructions.Count();
    Assert.That(SuperblockFormation.Run(fn), Is.EqualTo(expected));
    Assert.That(fn.AllInstructions.Count() - before, Is.LessThanOrEqualTo(16));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Trace_GivenOpaqueFunction_ThenNothingIsDuplicated() {
    var (fn, _, _, _, _, _) = Diamond();
    fn.HasErrorHandler = true;
    Assert.That(SuperblockFormation.Run(fn), Is.Zero);
    fn.HasErrorHandler = false;
    fn.HasInlineAsm = true;
    Assert.That(SuperblockFormation.Run(fn), Is.Zero);
  }

  [Test]
  public void Trace_GivenBackEdgeIntoJoin_ThenHeaderIsNotDuplicated() {
    var x = new IrArgument(IrType.I16, 0, "x");
    var fn = new IrFunction("loop", IrType.I16, [x]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var c = header.Append(new IrCmp(IrCmpPred.Eq, x, new IrConstantInt(IrType.I16, 0)));
    header.Append(new IrCondBr(c, latch, exit));
    latch.Append(new IrBr(header));
    exit.Append(new IrRet(x));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(SuperblockFormation.Run(fn), Is.Zero);
  }

  [Test]
  public void Trace_GivenAnEscapingValueAtTheUniqueContinuation_ThenTheContinuationMergesBothDefinitions() {
    var x = new IrArgument(IrType.I16, 0, "x");
    var fn = new IrFunction("f", IrType.I16, [x]);
    var entry = fn.CreateBlock("entry");
    var hot = fn.CreateBlock("hot");
    var cold = fn.CreateBlock("cold");
    var join = fn.CreateBlock("join");
    var first = fn.CreateBlock("first");
    var second = fn.CreateBlock("second");
    var third = fn.CreateBlock("third");
    var exit = fn.CreateBlock("exit");
    var condition = entry.Append(new IrCmp(IrCmpPred.Eq, x, new IrConstantInt(IrType.I16, 0)));
    entry.Append(new IrCondBr(condition, hot, cold));
    hot.Append(new IrBr(join));
    cold.Append(new IrBr(join));
    var payload = join.Append(new IrBinary(IrBinaryOp.Add, x, new IrConstantInt(IrType.I16, 1)));
    join.Append(new IrBr(first));
    first.Append(new IrBr(second));
    second.Append(new IrBr(third));
    third.Append(new IrBr(exit));
    var ret = exit.Append(new IrRet(payload));

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(SuperblockFormation.Run(fn), Is.EqualTo(1));
    var joinCopy = ((IrBr)hot.Terminator!).Target;
    var copyTail = fn.Blocks.Single(block => block.Label.StartsWith("sb.", StringComparison.Ordinal)
      && ((IrBr)block.Terminator!).Target == exit);
    var merge = exit.Phis.Single();
    Assert.Multiple(() => {
      Assert.That(merge.IncomingFrom(third), Is.SameAs(payload));
      Assert.That(merge.IncomingFrom(copyTail), Is.SameAs(joinCopy.Instructions.OfType<IrBinary>().Single()));
      Assert.That(ret.Value, Is.SameAs(merge));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Trace_GivenSourceEmptyLoopProvenance_ThenTheCandidateIsNotCopied() {
    var (fn, _, _, join, _, _) = Diamond();
    join.IsSourceEmptyLoopHeader = true;
    Assert.That(SuperblockFormation.Run(fn), Is.Zero);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Trace_GivenDirectValueUseOnTwoExits_ThenUnsafeCandidateIsRejected() {
    var (fn, _, _, join, payload, exitPhi) = Diamond();
    var exit = exitPhi.Parent!;
    var other = ((IrCondBr)join.Terminator!).IfFalse;
    exitPhi.ReplaceAllUsesWith(payload);
    exitPhi.EraseFromParent();
    other.Terminator!.EraseFromParent();
    other.Append(new IrRet(payload));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(SuperblockFormation.Run(fn), Is.Zero);
    Assert.That(exit.Parent, Is.SameAs(fn));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static (IrFunction Function, IrBasicBlock Hot, IrBasicBlock Cold, IrBasicBlock Join,
      IrBinary Payload, IrPhi ExitPhi) Diamond(int extra = 0) {
    var x = new IrArgument(IrType.I16, 0, "x");
    var fn = new IrFunction("f", IrType.I16, [x]);
    var entry = fn.CreateBlock("entry");
    var hot = fn.CreateBlock("hot");
    var cold = fn.CreateBlock("cold");
    var join = fn.CreateBlock("join");
    var exit = fn.CreateBlock("exit");
    var other = fn.CreateBlock("other");
    var condition = entry.Append(new IrCmp(IrCmpPred.Eq, x, new IrConstantInt(IrType.I16, 0)));
    entry.Append(new IrCondBr(condition, hot, cold));
    hot.Append(new IrBr(join));
    cold.Append(new IrBr(join));
    var phi = join.AppendPhi(new IrPhi(IrType.I16));
    phi.AddIncoming(new IrConstantInt(IrType.I16, 10), hot);
    phi.AddIncoming(new IrConstantInt(IrType.I16, 20), cold);
    var payload = join.Append(new IrBinary(IrBinaryOp.Add, phi, x));
    for (var i = 0; i < extra; ++i)
      join.Append(new IrBinary(IrBinaryOp.Add, phi, x));
    join.Append(new IrCondBr(condition, exit, other));
    var exitPhi = exit.AppendPhi(new IrPhi(IrType.I16));
    exitPhi.AddIncoming(payload, join);
    exit.Append(new IrRet(exitPhi));
    other.Append(new IrRet(x));
    return (fn, hot, cold, join, payload, exitPhi);
  }
}
