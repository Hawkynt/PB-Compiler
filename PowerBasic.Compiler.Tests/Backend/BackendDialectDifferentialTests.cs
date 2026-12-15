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

  private const string _idiomProgram = """
    10 DIM A%(19)
    20 FOR I% = 0 TO 19
    30 A%(I%) = 19 - I%
    40 NEXT I%
    50 A%(5) = 7
    60 FOR I% = 0 TO 18
    70 FOR J% = 0 TO 18 - I%
    80 IF A%(J%) > A%(J% + 1) THEN T% = A%(J%): A%(J%) = A%(J% + 1): A%(J% + 1) = T%
    90 NEXT J%
    100 NEXT I%
    110 M% = -32767
    120 FOR K% = 0 TO 19
    130 IF A%(K%) > M% THEN M% = A%(K%)
    140 NEXT K%
    150 F% = -1
    160 FOR K% = 0 TO 19
    170 IF A%(K%) = 7 THEN F% = K%: GOTO 190
    180 NEXT K%
    190 PRINT A%(0); A%(19); M%; F%
    200 P% = 3
    210 FOR I% = 1 TO 20
    220 P% = P% * (-1) + 7
    230 NEXT I%
    240 PRINT P%
    250 FOR I% = 1 TO 20
    260 S$ = S$ + CHR$(65)
    270 NEXT I%
    280 PRINT S$
    290 END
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
  public void Run_GivenAlgorithmicIdioms_WhenSpeedOptimized_ThenOutputMatchesPlainBuild(Dialect dialect) {
    var plain = new CodeGenerator(Bind(dialect, _idiomProgram)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, _idiomProgram)) { Optimize = true, OptimizeSpeed = true };
    var plainImage = plain.EmitExecutable();
    var optimizedImage = optimized.EmitExecutable();
    Assert.That(plain.Errors, Is.Empty, "plain: " + string.Join("; ", plain.Errors));
    Assert.That(optimized.Errors, Is.Empty, "optimized: " + string.Join("; ", optimized.Errors));

    var expected = Cpu8086.Run(plainImage);
    var actual = Cpu8086.Run(optimizedImage);
    Assert.Multiple(() => {
      Assert.That(expected.ExitCode, Is.Zero);
      Assert.That(actual.ExitCode, Is.EqualTo(expected.ExitCode));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
      Assert.That(expected.Output, Does.Contain("AAAAAAAAAAAAAAAAAAAA"));
    });
  }
}
