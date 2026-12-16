using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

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

  [TestCase(IrCmpPred.Sle, 3, true, false)]
  [TestCase(IrCmpPred.Sgt, 9, true, true)]
  [TestCase(IrCmpPred.Sle, 10, true, null)]
  [TestCase(IrCmpPred.Sge, 4, false, false)]
  [TestCase(IrCmpPred.Slt, 10, false, true)]
  public void Run_GivenAPreLoopComparison_ThenOnlyTheDecidableLatchUseFolds(
      IrCmpPred predicate, int bound, bool enterOnTrue, bool? expected) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var fn = new IrFunction("f", IrType.I1, [x]);
    var entry = fn.CreateBlock("entry");
    var loop = fn.CreateBlock("loop");
    var exit = fn.CreateBlock("exit");
    var eb = new IrBuilder(entry);
    var candidate = eb.Cmp(IrCmpPred.Sgt, x, IrBuilder.ConstI32(5));
    var guard = eb.Cmp(predicate, x, IrBuilder.ConstI32(bound));
    eb.CondBr(guard, enterOnTrue ? loop : exit, enterOnTrue ? exit : loop);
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

  [Test]
  public void Run_GivenAnAlternativeLoopEntry_ThenTheGuardDoesNotProveTheLatch() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var bypass = new IrArgument(IrType.I1, 1, "bypass");
    var fn = new IrFunction("f", IrType.I1, [x, bypass]);
    var entry = fn.CreateBlock("entry");
    var guarded = fn.CreateBlock("guarded");
    var loop = fn.CreateBlock("loop");
    var exit = fn.CreateBlock("exit");
    var eb = new IrBuilder(entry);
    var candidate = eb.Cmp(IrCmpPred.Sgt, x, IrBuilder.ConstI32(5));
    eb.CondBr(bypass, loop, guarded);
    var gb = new IrBuilder(guarded);
    gb.CondBr(gb.Cmp(IrCmpPred.Sle, x, IrBuilder.ConstI32(3)), loop, exit);
    new IrBuilder(loop).CondBr(candidate, loop, exit);
    new IrBuilder(exit).Ret(candidate);

    RangeCheckElim.Run(fn);

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(((IrCondBr)loop.Terminator!).Condition, Is.SameAs(candidate));
  }

  [TestCaseSource(nameof(_dialects))]
  public void Run_GivenPortableLoopProgram_ThenBothOptimizerModesPrintIdenticalBytes(Dialect dialect) {
    const string source = """
      10 B% = 5
      20 S% = 0
      30 FOR I% = 1 TO 6
      40 S% = S% + B%
      50 NEXT I%
      60 S% = S% + 1
      70 IF B% < 0 THEN 60
      80 PRINT S%
      90 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "emit: " + string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var baseline = Run(false);
    Assert.That(baseline.Trim(), Is.EqualTo("31"));
    Assert.That(Run(true), Is.EqualTo(baseline));
  }

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();
}
