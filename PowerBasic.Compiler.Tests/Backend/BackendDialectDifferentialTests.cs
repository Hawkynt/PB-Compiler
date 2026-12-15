using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Executed dialect gate for the IR middle end and x86-16 back end. Parser acceptance is insufficient:
/// every advertised dialect must survive lowering, route through the back end, assemble into an MZ
/// executable and print what the program computes: 2 * (1 + 2 + ... + 6) = 42.
/// </summary>
[TestFixture]
public sealed class BackendDialectDifferentialTests {

  private const string _portableProgram = """
    10 A% = 0
    20 FOR I% = 1 TO 6
    30 A% = A% + I%
    40 NEXT I%
    50 A% = A% * 2
    60 PRINT A%
    70 END
    """;

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  private static SemanticModel Bind(Dialect dialect, string source = _portableProgram) {
    var model = Binder.Bind(
      Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect),
      dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  /// <summary>
  /// Given an advertised dialect, when the program is compiled and executed, then the image must have
  /// used the back end, print the sum and exit cleanly.
  /// </summary>
  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenAnyAdvertisedDialect_ThenTheBackEndProducesAnExecutablePrintingTheSum(Dialect dialect) {
    var routed = new CodeGenerator(Bind(dialect)) { Optimize = true};

    var routedImage = routed.EmitExecutable();

    Assert.Multiple(() => {
      Assert.That(routed.Errors, Is.Empty, "routed: " + string.Join("; ", routed.Errors));
      Assert.That(routed.BackendRoutedNames, Does.Contain("main"), "the back end declined the portable core");
    });

    var routedRun = Cpu8086.Run(routedImage);
    Assert.Multiple(() => {
      Assert.That(routedRun.ExitCode, Is.Zero);
      Assert.That(routedRun.Output.Trim(), Is.EqualTo("42"));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenFixedArray_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(3)
      20 FOR I% = 1 TO 3
      30 A%(I%) = I% + 19
      40 NEXT I%
      50 PRINT A%(1) + A%(3)
      60 END
      """;
    var baseline = new CodeGenerator(Bind(dialect, source)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, source)) { Optimize = true };
    var baselineImage = baseline.EmitExecutable();
    var optimizedImage = optimized.EmitExecutable();

    Assert.That(baseline.Errors, Is.Empty);
    Assert.That(optimized.Errors, Is.Empty);
    var baselineRun = Cpu8086.Run(baselineImage);
    var optimizedRun = Cpu8086.Run(optimizedImage);
    Assert.Multiple(() => {
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(optimizedRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("42"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPortableTranspose_ThenBothOptimizerModesPreserveEveryElement(Dialect dialect)
    => CheckTranspose(dialect, "");

  [Test]
  public void Run_Given486SpeedTranspose_ThenBothOptimizerModesPreserveEveryElement()
    => CheckTranspose(Dialect.Pb36, "$CPU 80486\n$OPTIMIZE SPEED\n");

  private static void CheckTranspose(Dialect dialect, string directives) {
    const string source = """
      10 DIM A%(18,20)
      20 DIM B%(20,18)
      30 FOR I% = 0 TO 18
      40 FOR J% = 0 TO 20
      50 A%(I%,J%) = I% * 100 + J%
      60 NEXT J%
      70 NEXT I%
      80 FOR I% = 0 TO 18
      90 FOR J% = 0 TO 20
      100 B%(J%,I%) = A%(I%,J%)
      110 NEXT J%
      120 NEXT I%
      130 E% = 0
      140 IF I% <> 19 THEN E% = E% + 1
      150 IF J% <> 21 THEN E% = E% + 1
      160 FOR I% = 0 TO 18
      170 FOR J% = 0 TO 20
      180 IF B%(J%,I%) <> I% * 100 + J% THEN E% = E% + 1
      190 NEXT J%
      200 NEXT I%
      210 PRINT E%
      220 END
      """;

    string Run(bool optimize) {
      var model = Binder.Bind(
        Parser.Parse(Lexer.Tokenize(directives + source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var unoptimized = Run(false);
    var optimized = Run(true);
    Assert.Multiple(() => {
      Assert.That(unoptimized.Trim(), Is.EqualTo("0"), "analytical oracle: every element and counter is correct");
      Assert.That(optimized, Is.EqualTo(unoptimized), "byte-identical console output");
    });
  }
}
