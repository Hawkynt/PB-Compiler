using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ReductionTreeDialectTests {

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  // Line numbers and INTEGER suffixes keep the source in the common dialect subset.
  private const string _SOURCE = """
    10 FOR I% = 1 TO 3
    20 A% = I% + 1
    30 B% = I% + 2
    40 C% = I% + 3
    50 D% = I% + 4
    60 E% = I% + 5
    70 F% = I% + 6
    80 G% = I% + 7
    90 H% = I% + 8
    100 PRINT A% + B% + C% + D% + E% + F% + G% + H%
    110 NEXT I%
    120 END
    """;

  [TestCaseSource(nameof(_dialects))]
  [Category("Slow")]
  public void Run_GivenPortableReduction_WhenOptimizerToggles_ThenOutputIsByteIdentical(Dialect dialect) {
    var baseline = Run(dialect, _SOURCE, false);
    var optimized = Run(dialect, _SOURCE, true);
    Assert.That(optimized, Is.EqualTo(baseline));
    Assert.That(optimized.Trim().Split('\n').Select(line => line.Trim()), Is.EqualTo(new[] { "44", "52", "60" }));
  }

  [Test]
  public void Run_GivenPentiumSpeedReduction_WhenOptimizerToggles_ThenOutputIsByteIdentical() {
    var source = "$CPU 80586\n$OPTIMIZE SPEED\n" + _SOURCE;
    Assert.That(Run(Dialect.Pb36, source, true), Is.EqualTo(Run(Dialect.Pb36, source, false)));
  }

  private static string Run(Dialect dialect, string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
  }
}
