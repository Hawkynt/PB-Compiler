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

  [TestCase(false)]
  [TestCase(true)]
  public void GivenOptimizationMode_WhenProductionLowers_ThenOnlyOptimizedOutputIsCombined(bool optimize) {
    var generator = new CodeGenerator(Bind(_SOURCE)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    var module = generator.BackendModuleForTesting!;
    Assert.That(module.RepresentationStage, Is.EqualTo(IrRepresentationStage.LowIr));
    var calls = module.FindFunction("main")!.AllInstructions.OfType<IrCall>().ToArray();
    if (optimize)
      Assert.That(calls.Length, Is.EqualTo(1));
    else
      Assert.That(calls.Length, Is.GreaterThan(1));
    Assert.That(Cpu8086.Run(image).Output, Is.EqualTo(_EXPECTED));
  }

  [TestCase(32750, true)]
  [TestCase(32751, false)]
  public void GivenPayloadBoundary_WhenLowered_ThenOnlyRepresentablePayloadIsCombined(int size, bool accepted) {
    var module = new IrModule("boundary") { OwnsProcedureAbi = true };
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var print = module.AddFunction(new IrFunction("rt_print_str", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var block = main.CreateBlock("entry");
    var bytes = Enumerable.Repeat((byte)'A', size - 1).ToArray();
    block.Append(new IrCall(IrType.Void, print,
      [module.AddStringConstant(bytes), new IrConstantInt(IrType.I32, bytes.Length)]));
    block.Append(new IrCall(IrType.Void, print,
      [module.AddStringConstant([(byte)'B']), new IrConstantInt(IrType.I32, 1)]));
    block.Append(new IrRet());
    Assert.That(TrivialIoLowering.Run(module), Is.EqualTo(accepted ? 1 : 0));
    Assert.That(main.AllInstructions.OfType<IrCall>().Count(), Is.EqualTo(accepted ? 1 : 2));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void GivenFullZoneAndNewline_WhenLowered_ThenBothAdvanceByFourteenColumns() {
    var module = Lower("PRINT \"12345678901234\",\nPRINT\nPRINT \"\",\"X\"\nEND");
    Assert.That(TrivialIoLowering.Run(module), Is.GreaterThan(0));
    var call = module.FindFunction("main")!.AllInstructions.OfType<IrCall>().Single();
    Assert.That(((IrGlobalVariable)call.Args.First()).Bytes,
      Is.EqualTo(Encoding.ASCII.GetBytes("12345678901234" + new string(' ', 14) + "\r\n"
        + new string(' ', 14) + "X\r\n")));
  }

  [Test]
  public void GivenExplicitExitCode_WhenCompiled_ThenExitCodeIsPreserved() {
    var generator = new CodeGenerator(Bind("PRINT \"A\"\nEND 7")) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.Multiple(() => {
      Assert.That(run.Output, Is.EqualTo("A\r\n"));
      Assert.That(run.ExitCode, Is.EqualTo(7));
    });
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
