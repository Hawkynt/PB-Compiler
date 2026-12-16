using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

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

  [TestCase(false, false, false, true)]
  [TestCase(true, false, false, false)]
  [TestCase(false, true, false, true)]
  [TestCase(false, true, true, false)]
  [TestCase(false, false, true, true)]
  public void GivenPretestedLoop_WhenHoisted_ThenEntryAndEffectOrderArePreserved(
      bool observableBeforeCheck, bool varyingIndex, bool observableAfterCheck, bool expected) {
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
    if (observableAfterCheck)
      l.Call(IrType.Void, new IrFunction("observe", IrType.Void, []));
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

  [TestCase(IrCmpPred.Slt, 1, true)]
  [TestCase(IrCmpPred.Sgt, -1, true)]
  [TestCase(IrCmpPred.Sle, 1, false)]
  [TestCase(IrCmpPred.Sge, -1, false)]
  [TestCase(IrCmpPred.Slt, 2, false)]
  public void GivenUnknownLimit_WhenWidening_ThenOnlyWrapFreeUnitStepsMove(
      IrCmpPred predicate, int step, bool expected) {
    var start = new IrArgument(IrType.I32, 0, "start");
    var limit = new IrArgument(IrType.I32, 1, "limit");
    var fn = new IrFunction("f", IrType.Void, [start, limit]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(entry).Br(header);
    var h = new IrBuilder(header);
    var i = h.Phi(IrType.I32);
    i.AddIncoming(start, entry);
    h.CondBr(h.Cmp(predicate, i, limit), body, exit);
    Guard(fn, body, latch, i);
    var l = new IrBuilder(latch);
    i.AddIncoming(l.Add(i, IrBuilder.ConstI32(step)), latch);
    l.Br(header);
    new IrBuilder(exit).Ret();

    Assert.That(BoundsCheckMotion.Run(fn), Is.EqualTo(expected ? 1 : 0));
    Assert.That(entry.Terminator, expected ? Is.TypeOf<IrCondBr>() : Is.TypeOf<IrBr>());
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void GivenCheckedBasicLoop_WhenOptimized_ThenOutputAndErrorOrderMatchFaithful(bool printBefore) {
    var source = """
      $ERROR BOUNDS ON
      DECLARE SUB Walk(BYVAL x%, BYVAL n%)
      Walk 2, 2
      Walk 99, 0
      PRINT "empty complete"
      Walk 99, 2
      PRINT "unreachable"
      END
      SUB Walk(BYVAL x%, BYVAL n%) NOINLINE
        DIM a%(0 TO 9)
        FOR i% = 1 TO n%
          {BEFORE}
          PRINT a%(x%) + a%(x%)
        NEXT i%
      END SUB
      """.Replace("{BEFORE}", printBefore ? "PRINT \"before access\"" : "");

    string Execute(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
        "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
      Assert.That(fault, Is.Null, "execution fault: " + fault);
      return cpu.Output;
    }

    var faithful = Execute(false);
    var optimized = Execute(true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(optimized, Does.Contain("empty complete"));
      Assert.That(optimized, Does.Contain("RUNTIME ERROR"));
      Assert.That(optimized, Does.Not.Contain("unreachable"));
    });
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
