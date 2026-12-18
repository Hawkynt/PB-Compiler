using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class DivisionSpecialCasesExecutionTests {

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  private const string _PROGRAM = """
    10 FOR I% = 0 TO 10
    20 PRINT I% \ 1
    30 PRINT I% MOD 1
    40 PRINT I% \ (-1!)
    50 PRINT I% MOD (-1!)
    60 PRINT I% \ 20
    70 PRINT I% MOD 20
    80 PRINT I% MOD 8
    90 NEXT I%
    100 FOR I% = -10 TO -1
    110 PRINT I% \ 20
    120 PRINT I% MOD 20
    130 PRINT I% MOD 8
    140 NEXT I%
    150 END
    """;

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void GivenPortableIntegerDivision_WhenCompiledInBothModes_ThenOutputIsUnchanged(Dialect dialect) {
    var faithful = Run(dialect, optimize: false);
    var optimized = Run(dialect, optimize: true);
    var expected = Enumerable.Range(0, 11)
      .SelectMany(i => new[] { i, 0, -i, 0, 0, i, i % 8 })
      .Concat(Enumerable.Range(-10, 10).SelectMany(i => new[] { 0, i, i % 8 }))
      .Select(i => i.ToString());

    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful), "optimization must preserve the complete output");
      Assert.That(optimized.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()),
        Is.EqualTo(expected), "both builds must compute truncation-toward-zero division and signed remainder");
    });
  }

  private static string Run(Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_PROGRAM, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }
}
