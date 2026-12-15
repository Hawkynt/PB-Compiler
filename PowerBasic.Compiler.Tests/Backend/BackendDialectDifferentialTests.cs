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

  private const string _affineProgram = """
    10 FOR K% = 1 TO 3
    20 B% = K% * 7
    30 S% = K% + 2
    40 T% = K% + 4
    50 FOR I% = S% TO T%
    60 J% = B% + I% * K%
    70 PRINT J%
    80 NEXT I%
    90 PRINT I%
    100 NEXT K%
    110 END
    """;

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenRuntimeAffineLoop_ThenBothModesPrintIdenticalValues(Dialect dialect) {
    var faithful = new CodeGenerator(Bind(dialect, _affineProgram)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, _affineProgram)) { Optimize = true };
    var faithfulImage = faithful.EmitExecutable();
    var optimizedImage = optimized.EmitExecutable();
    Assert.That(faithful.Errors, Is.Empty);
    Assert.That(optimized.Errors, Is.Empty);

    var baseline = Cpu8086.Run(faithfulImage);
    var actual = Cpu8086.Run(optimizedImage);
    Assert.Multiple(() => {
      Assert.That(baseline.ExitCode, Is.Zero);
      Assert.That(actual.ExitCode, Is.Zero);
      Assert.That(actual.Output, Is.EqualTo(baseline.Output));
      Assert.That(actual.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        Is.EqualTo(new[] { "10", "11", "12", "6", "22", "24", "26", "7", "36", "39", "42", "8" }));
    });
  }
}
