using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class StringSelfAssignmentTests {
  private const string _SELF = """
    s$ = "hello"
    S$ = s$
    PRINT s$
    END
    """;

  private static SemanticModel Bind(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static IrModule Lower(string source) {
    var module = IrLowering.TryLowerModule(Bind(source, Dialect.Pb36), out var why);
    Assert.That(module, Is.Not.Null, why);
    return module!;
  }

  private static int Calls(IrFunction fn, string name)
    => fn.AllInstructions.OfType<IrCall>().Count(call => (call.Callee as IrFunction)?.Name == name);

  [TestCase(false)]
  [TestCase(true)]
  public void GivenSelfAssignment_WhenPromoted_ThenOnlyOptimizingModeRemovesBothOwnershipCalls(bool optimize) {
    var module = Lower(_SELF);
    var main = module.FindFunction("main")!;
    var copies = Calls(main, "rt_str_dup");
    var frees = Calls(main, "rt_str_free");
    Assert.That(copies, Is.GreaterThanOrEqualTo(1));
    Assert.That(frees, Is.GreaterThanOrEqualTo(1));

    if (optimize)
      Mem2Reg.Run(main);
    else
      Mem2Reg.RunForFaithfulSelection(main);

    Assert.Multiple(() => {
      Assert.That(Calls(main, "rt_str_dup"), Is.EqualTo(copies - (optimize ? 1 : 0)));
      Assert.That(Calls(main, "rt_str_free"), Is.EqualTo(frees - (optimize ? 1 : 0)));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void GivenSelfComparison_WhenPromoted_ThenBothCopiesAndConsumingCompareDisappear() {
    var module = Lower("""
      s$ = CHR$(INP(&H60))
      PRINT s$ = s$
      PRINT s$ <> s$
      END
      """);
    var main = module.FindFunction("main")!;
    Assert.That(Calls(main, "rt_str_compare"), Is.EqualTo(2));

    Mem2Reg.Run(main);

    Assert.Multiple(() => {
      Assert.That(Calls(main, "rt_str_compare"), Is.Zero);
      Assert.That(Calls(main, "rt_str_dup"), Is.Zero);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void GivenDifferentStringCells_WhenPromoted_ThenCopiesAndComparisonRemain() {
    var module = Lower("""
      a$ = "one"
      b$ = a$
      PRINT a$ = b$
      PRINT a$
      END
      """);
    var main = module.FindFunction("main")!;
    var copies = Calls(main, "rt_str_dup");

    Mem2Reg.Run(main);

    Assert.Multiple(() => {
      Assert.That(Calls(main, "rt_str_dup"), Is.EqualTo(copies));
      Assert.That(Calls(main, "rt_str_compare"), Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void GivenEmptyAndNonemptyStrings_WhenExecuted_ThenBothModesPreserveValueAndIndependence(Dialect dialect) {
    const string source = """
      10 S$ = S$
      20 IF S$ = S$ THEN PRINT "empty"
      30 S$ = "hello"
      40 FOR I% = 1 TO 5
      50 S$ = S$
      60 NEXT I%
      70 IF S$ = S$ THEN PRINT S$
      80 IF S$ <> S$ THEN PRINT "wrong"
      90 T$ = S$
      100 S$ = "new"
      110 PRINT T$
      120 PRINT S$
      130 END
      """;
    var faithful = Execute(source, dialect, false);
    var optimized = Execute(source, dialect, true);
    Assert.Multiple(() => {
      Assert.That(faithful.Replace("\r\n", "\n").TrimEnd(), Is.EqualTo("empty\nhello\nhello\nnew"));
      Assert.That(optimized, Is.EqualTo(faithful));
    });
  }

  private static string Execute(string source, Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }
}
