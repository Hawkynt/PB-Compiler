using System.Text;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class TrivialIoLoweringTests {

  private const string _SOURCE = """
    10 PRINT "A", -12;
    20 PRINT "B"
    30 PRINT
    40 PRINT "$";
    50 END
    """;

  private const string _EXPECTED = "A             -12 B\r\n\r\n$";

  private static SemanticModel Bind(string source, Dialect dialect = Dialect.Pb36) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static IrModule Lower(string source) {
    var module = IrLowering.TryLowerModule(Bind(source))!;
    Assert.That(module, Is.Not.Null);
    module.OwnsProcedureAbi = true;
    IrMiddleEndPipeline.Standard().RunOnModule(module);
    ConstantNumericPrint.Run(module);
    return module;
  }

  [Test]
  public void GivenConstantPrints_WhenLowered_ThenOneByteStringRemains() {
    var module = Lower(_SOURCE);
    Assert.That(TrivialIoLowering.Run(module), Is.GreaterThan(0));
    var call = module.FindFunction("main")!.AllInstructions.OfType<IrCall>().Single();
    Assert.Multiple(() => {
      Assert.That(((IrFunction)call.Callee).Name, Is.EqualTo("rt_print_str"));
      Assert.That(((IrGlobalVariable)call.Args.First()).Bytes, Is.EqualTo(Encoding.ASCII.GetBytes(_EXPECTED)));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
      Assert.That(TrivialIoLowering.Run(module), Is.Zero);
    });
  }

  [TestCase("PRINT \"A\"\nPRINT TAB(10); \"B\"\nEND")]
  [TestCase("PRINT \"A\"\nINPUT A%\nPRINT A%\nEND")]
  [TestCase("PRINT \"A\"\nOPEN \"O.TXT\" FOR OUTPUT AS #1\nPRINT #1, \"B\"\nCLOSE #1\nEND")]
  public void GivenOtherEffects_WhenLowered_ThenNoPartialRewrite(string source) {
    var module = Lower(source);
    var before = module.FindFunction("main")!.AllInstructions.ToArray();
    Assert.That(TrivialIoLowering.Run(module), Is.Zero);
    Assert.That(module.FindFunction("main")!.AllInstructions, Is.EqualTo(before));
  }

  [Test]
  public void GivenUnownedEntry_WhenLowered_ThenNoRewrite() {
    var module = Lower(_SOURCE);
    module.OwnsProcedureAbi = false;
    Assert.That(TrivialIoLowering.Run(module), Is.Zero);
  }

  [TestCaseSource(nameof(AllDialects))]
  public void GivenAnyDialect_WhenBothModesExecute_ThenOutputAndExitAgree(Dialect dialect) {
    foreach (var optimize in new[] { false, true }) {
      var generator = new CodeGenerator(Bind(_SOURCE, dialect)) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var run = Cpu8086.Run(image);
      Assert.Multiple(() => {
        Assert.That(run.Output, Is.EqualTo(_EXPECTED));
        Assert.That(run.ExitCode, Is.Zero);
      });
    }
  }

  private static Dialect[] AllDialects => Enum.GetValues<Dialect>();
}
