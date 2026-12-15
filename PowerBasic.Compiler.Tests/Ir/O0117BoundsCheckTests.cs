using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0117BoundsCheckTests {

  [TestCase(false, false, 1)]
  [TestCase(true, false, 0)]
  [TestCase(false, true, 0)]
  public void GivenTwoChecks_WhenMerged_ThenOnlyAnEquivalentDominatedCheckDisappears(
      bool changedIndex, bool bypass, int expected) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var y = new IrArgument(IrType.I32, 1, "y");
    var choose = new IrArgument(IrType.I1, 2, "choose");
    var fn = new IrFunction("f", IrType.Void, [x, y, choose]);
    var entry = fn.CreateBlock("entry");
    var first = fn.CreateBlock("first");
    var middle = fn.CreateBlock("middle");
    var exit = fn.CreateBlock("exit");
    if (bypass)
      new IrBuilder(entry).CondBr(choose, first, middle);
    else
      new IrBuilder(entry).Br(first);
    Guard(fn, first, middle, x);
    Guard(fn, middle, exit, changedIndex ? y : x);
    new IrBuilder(exit).Ret();

    Assert.That(BoundsCheckMotion.Run(fn), Is.EqualTo(expected));
    Assert.That(middle.Terminator, expected == 1 ? Is.TypeOf<IrBr>() : Is.TypeOf<IrCondBr>());
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false, false, true)]
  [TestCase(true, false, false)]
  [TestCase(false, true, true)]
  public void GivenPretestedLoop_WhenHoisted_ThenEntryAndEffectOrderArePreserved(
      bool observableBeforeCheck, bool varyingIndex, bool expected) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var n = new IrArgument(IrType.I32, 1, "n");
    var fn = new IrFunction("f", IrType.Void, [x, n]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(entry).Br(header);
    var h = new IrBuilder(header);
    var i = h.Phi(IrType.I32);
    i.AddIncoming(IrBuilder.ConstI32(0), entry);
    h.CondBr(h.Cmp(IrCmpPred.Slt, i, n), body, exit);
    if (observableBeforeCheck)
      new IrBuilder(body).Call(IrType.Void, new IrFunction("observe", IrType.Void, []));
    Guard(fn, body, latch, varyingIndex ? i : x);
    var l = new IrBuilder(latch);
    i.AddIncoming(l.Add(i, IrBuilder.ConstI32(1)), latch);
    l.Br(header);
    new IrBuilder(exit).Ret();

    Assert.That(BoundsCheckMotion.Run(fn), expected ? Is.Positive : Is.Zero);
    Assert.That(entry.Terminator, expected ? Is.TypeOf<IrCondBr>() : Is.TypeOf<IrBr>());
    if (expected) {
      var condition = ((IrCondBr)entry.Terminator!).Condition;
      Assert.That(condition, Is.TypeOf<IrBinary>(), "a pretested loop must gate the trap on its first entry");
      Assert.That(((IrBinary)condition).Op, Is.EqualTo(IrBinaryOp.And));
      Assert.That(body.Terminator, Is.TypeOf<IrBr>());
    }
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static void Guard(IrFunction fn, IrBasicBlock block, IrBasicBlock next, IrValue index) {
    var trap = fn.CreateBlock("trap." + block.Label);
    var builder = new IrBuilder(block);
    var low = builder.Cmp(IrCmpPred.Slt, index, IrBuilder.ConstI32(0));
    var high = builder.Cmp(IrCmpPred.Sgt, index, IrBuilder.ConstI32(9));
    builder.CondBr(builder.Or(low, high), trap, next);
    var t = new IrBuilder(trap);
    t.Call(IrType.Void, new IrFunction("rt_error", IrType.Void, [new IrArgument(IrType.I32, 0)]),
      IrBuilder.ConstI32(9));
    t.Unreachable();
  }
}
