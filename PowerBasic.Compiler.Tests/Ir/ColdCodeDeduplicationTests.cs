using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ColdCodeDeduplicationTests {

  [TestCase(6, 6, 1)]
  [TestCase(9, 9, 1)]
  [TestCase(6, 9, 0)]
  public void Run_GivenTwoErrorStubs_WhenCompared_ThenOnlyIdenticalErrorsShareCode(
      int firstCode, int secondCode, int expected) {
    var a = new IrArgument(IrType.I1, 0, "a");
    var b = new IrArgument(IrType.I1, 1, "b");
    var fn = new IrFunction("f", IrType.Void, [a, b]);
    var error = new IrFunction("rt_error", IrType.Void, [new IrArgument(IrType.I32, 0)]);
    var entry = fn.CreateBlock("entry");
    var first = fn.CreateBlock("first");
    var next = fn.CreateBlock("next");
    var second = fn.CreateBlock("second");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(entry).CondBr(a, first, next);
    new IrBuilder(next).CondBr(b, second, exit);
    EmitError(first, error, firstCode);
    EmitError(second, error, secondCode);
    new IrBuilder(exit).Ret();

    Assert.That(ColdCodeDeduplication.Run(fn), Is.EqualTo(expected));
    Assert.Multiple(() => {
      Assert.That(((IrCondBr)entry.Terminator!).IfTrue, Is.SameAs(first));
      Assert.That(((IrCondBr)next.Terminator!).IfTrue, Is.SameAs(expected == 1 ? first : second));
      Assert.That(fn.Blocks.Count, Is.EqualTo(5 - expected));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(ColdCodeDeduplication.Run(fn), Is.Zero);
    });
  }

  [TestCase(true, true, 1)]
  [TestCase(false, true, 0)]
  [TestCase(true, false, 0)]
  public void Run_GivenCleanupTails_WhenColdAndCongruent_ThenShareOnlyTheColdSequence(
      bool secondIsCold, bool sameOperand, int expected) {
    var a = new IrArgument(IrType.I32, 0, "a");
    var b = new IrArgument(IrType.I32, 1, "b");
    var fn = new IrFunction("f", IrType.Void, [a, b]);
    var cleanup = new IrFunction("cleanup", IrType.Void, [new IrArgument(IrType.I32, 0)]);
    var entry = fn.CreateBlock("entry");
    var first = fn.CreateBlock("first");
    var next = fn.CreateBlock("next");
    var second = fn.CreateBlock("second");
    var exit = fn.CreateBlock("exit");

    var be = new IrBuilder(entry);
    be.CondBr(be.Cmp(IrCmpPred.Eq, a, IrBuilder.ConstI32(0)), first, next);
    var bn = new IrBuilder(next);
    bn.CondBr(bn.Cmp(IrCmpPred.Eq, b, IrBuilder.ConstI32(secondIsCold ? 0 : 7)), second, exit);
    EmitCleanup(first, cleanup, a, exit);
    EmitCleanup(second, cleanup, sameOperand ? a : b, exit);
    new IrBuilder(exit).Ret();

    Assert.That(ColdCodeDeduplication.Run(fn), Is.EqualTo(expected));
    Assert.Multiple(() => {
      Assert.That(((IrCondBr)next.Terminator!).IfTrue, Is.SameAs(expected == 1 ? first : second));
      Assert.That(fn.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(2 - expected));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenHiddenErrorControlFlow_WhenCompared_ThenNoBlocksAreChanged() {
    var fn = new IrFunction("f", IrType.Void, []) { HasErrorHandler = true };
    var entry = fn.CreateBlock("entry");
    new IrBuilder(entry).Ret();
    Assert.That(ColdCodeDeduplication.Run(fn), Is.Zero);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Standard_GivenEitherObjective_WhenConstructed_ThenColdDeduplicationIsEnabled(bool speed) {
    var plan = IrMiddleEndPipeline.Standard(optimizeForSpeed: speed, optimizeForSize: !speed).PassPlan;
    Assert.That(plan.Select(pass => pass.Name), Does.Contain("cold-dedup"));
    Assert.That(IrMiddleEndPipeline.Legalize().PassPlan.Select(pass => pass.Name), Does.Not.Contain("cold-dedup"));
  }

  private static void EmitError(IrBasicBlock block, IrFunction error, int code) {
    var builder = new IrBuilder(block);
    builder.Call(IrType.Void, error, IrBuilder.ConstI32(code));
    builder.Unreachable();
  }

  private static void EmitCleanup(IrBasicBlock block, IrFunction cleanup, IrValue value, IrBasicBlock exit) {
    var builder = new IrBuilder(block);
    var local = builder.Add(value, IrBuilder.ConstI32(1));
    builder.Call(IrType.Void, cleanup, local);
    builder.Br(exit);
  }
}
