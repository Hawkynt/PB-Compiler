using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class StringBuilderCapacityTests {

  private const string _SOURCE = """
    10 DIM p$(2)
    20 p$(1) = "ab"
    30 p$(2) = "xyz"
    40 s$ = "start:"
    50 FOR i% = 1 TO 120
    60 j% = 1 + (i% MOD 2)
    70 t$ = SPACE$(200)
    80 s$ = s$ + p$(j%) + ","
    90 NEXT i%
    100 PRINT LEN(s$)
    110 PRINT LEFT$(s$, 20)
    120 PRINT RIGHT$(s$, 14)
    130 PRINT p$(1); p$(2)
    140 PRINT LEN(t$)
    150 END
    """;

  private static IEnumerable<TestCaseData> Cases()
    => from dialect in Enum.GetValues<Dialect>()
       from optimize in new[] { false, true }
       select new TestCaseData(dialect, optimize);

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenDisplacedBuilderAndVariableSuffixes_ThenBytesAndBorrowedSourcesSurvive(
      Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    var expected = "start:" + string.Concat(Enumerable.Repeat("xyz,ab,", 60));
    Assert.Multiple(() => {
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Output.Replace("\r\n", "\n"), Is.EqualTo(
        $" {expected.Length} \n{expected[..20]}\n{expected[^14..]}\nabxyz\n 200 \n"));
    });
  }
}
