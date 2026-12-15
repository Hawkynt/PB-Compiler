using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class LoopPhiConstantsTests {

  [Test]
  public void Run_GivenAnUnchangedLoopPhi_ThenSccpRemovesItAndFoldsItsUses() {
    var repeat = new IrArgument(IrType.I1, 0, "repeat");
    var fn = new IrFunction("f", IrType.I32, [repeat]);
    var entry = fn.CreateBlock("entry");
    var loop = fn.CreateBlock("loop");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(entry).Br(loop);
    var builder = new IrBuilder(loop);
    var phi = builder.Phi(IrType.I32);
    phi.AddIncoming(IrBuilder.ConstI32(5), entry);
    phi.AddIncoming(phi, loop);
    builder.CondBr(repeat, loop, exit);
    new IrBuilder(exit).Ret(phi);

    Sccp.Run(fn);

    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(loop.Phis, Is.Empty);
      Assert.That(IrPrinter.Print(fn), Does.Contain("ret i32 5"));
      Assert.That(loop.Terminator, Is.TypeOf<IrCondBr>());
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenAChangingOrUnknownLoopPhi_ThenSccpKeepsIt(bool changes) {
    var repeat = new IrArgument(IrType.I1, 0, "repeat");
    var seed = new IrArgument(IrType.I32, 1, "seed");
    var fn = new IrFunction("f", IrType.I32, [repeat, seed]);
    var entry = fn.CreateBlock("entry");
    var loop = fn.CreateBlock("loop");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(entry).Br(loop);
    var builder = new IrBuilder(loop);
    var phi = builder.Phi(IrType.I32);
    phi.AddIncoming(changes ? IrBuilder.ConstI32(5) : seed, entry);
    phi.AddIncoming(changes ? builder.Add(phi, IrBuilder.ConstI32(1)) : phi, loop);
    builder.CondBr(repeat, loop, exit);
    new IrBuilder(exit).Ret(phi);

    Sccp.Run(fn);

    Assert.Multiple(() => {
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(loop.Phis, Does.Contain(phi));
      Assert.That(exit.Terminator!.GetOperand(0), Is.SameAs(phi));
    });
  }

  [TestCase(IrCmpPred.Sle, 3, false)]
  [TestCase(IrCmpPred.Sgt, 9, true)]
  [TestCase(IrCmpPred.Sle, 10, null)]
  public void Run_GivenAPreLoopComparison_ThenOnlyTheDecidableLatchUseFolds(
      IrCmpPred predicate, int bound, bool? expected) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var fn = new IrFunction("f", IrType.I1, [x]);
    var entry = fn.CreateBlock("entry");
    var loop = fn.CreateBlock("loop");
    var exit = fn.CreateBlock("exit");
    var eb = new IrBuilder(entry);
    var candidate = eb.Cmp(IrCmpPred.Sgt, x, IrBuilder.ConstI32(5));
    var guard = eb.Cmp(predicate, x, IrBuilder.ConstI32(bound));
    eb.CondBr(guard, loop, exit);
    new IrBuilder(loop).CondBr(candidate, loop, exit);
    new IrBuilder(exit).Ret(candidate);

    RangeCheckElim.Run(fn);

    Assert.That(exit.Terminator!.GetOperand(0), Is.SameAs(candidate));
    var condition = ((IrCondBr)loop.Terminator!).Condition;
    if (expected is { } known)
      Assert.That(condition, Is.TypeOf<IrConstantInt>().And.Property("IsZero").EqualTo(!known));
    else
      Assert.That(condition, Is.SameAs(candidate));

    SimplifyCfg.Run(fn);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    if (expected is null)
      Assert.That(loop.Terminator, Is.TypeOf<IrCondBr>());
    else if (expected.Value)
      Assert.That(((IrBr)loop.Terminator!).Target, Is.SameAs(loop), "nontermination remains observable");
    else
      Assert.That(loop.Successors, Does.Not.Contain(loop));
  }
}
