using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture, Category("Slow")]
public sealed class SoftwarePipelineExecutionTests {
  private const string _BODY = """
    FOR i% = 0 TO 31
      a%(i%) = i% XOR 123
    NEXT i%
    FOR i% = 0 TO 31
      b%(i%) = a%(i%) XOR 7
    NEXT i%
    PRINT i%
    FOR i% = 0 TO 31
      PRINT b%(i%)
    NEXT i%
    END
    """;

  private static readonly Dialect[] _DIALECTS = [
    Dialect.Tb10, Dialect.Tb11, Dialect.Pb21, Dialect.Pb30, Dialect.Pb32, Dialect.Pb35, Dialect.Pb36,
    Dialect.Qb10, Dialect.Qb45, Dialect.Pds70, Dialect.Pds71,
  ];

  private static string Run(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return DosBoxRunner.Run(image);
  }

  [TestCaseSource(nameof(_DIALECTS))]
  public void Execute_GivenWordArrayLoop_WhenOptimizerToggled_ThenOutputIsIdentical(Dialect dialect) {
    var source = "DIM a%(31), b%(31), i%\n" + _BODY;
    Assert.That(Run(source, dialect, true), Is.EqualTo(Run(source, dialect, false)));
  }

  [Test]
  public void Execute_GivenPentiumSpeedWordLoop_ThenOutputIsIdenticalToScalar() {
    var source = "$CPU 80586\n$OPTIMIZE SPEED\nDIM SHARED a%(0 TO 31), b%(0 TO 31)\nDIM i%\n" + _BODY;
    Assert.That(Run(source, Dialect.Pb36, true), Is.EqualTo(Run(source, Dialect.Pb36, false)));
  }
}
