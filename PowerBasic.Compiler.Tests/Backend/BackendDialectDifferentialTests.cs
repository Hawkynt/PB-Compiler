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

  // The expected result is calculated from the original sequential array updates, not from either
  // compiled image. Both modes must agree byte-for-byte, including the dialect's output formatting.
  private const string _libraryProgram = """
    10 DIM A%(12), B%(12)
    20 FOR I% = 0 TO 11
    30 A%(I%) = I% + 1
    40 NEXT I%
    50 FOR I% = 0 TO 11
    60 B%(I%) = A%(I%)
    70 NEXT I%
    80 FOR I% = 0 TO 9
    90 A%(I%) = A%(I% + 2)
    100 NEXT I%
    110 FOR I% = 9 TO 0 STEP -1
    120 B%(I% + 2) = B%(I%)
    130 NEXT I%
    140 F% = 0
    150 FOR I% = 0 TO 11
    160 IF A%(I%) = 9 THEN F% = I%
    170 NEXT I%
    180 P% = 3
    190 FOR I% = 1 TO 16
    200 P% = P% * (-1)
    210 NEXT I%
    220 IF A%(0) = 3 AND A%(9) = 12 AND B%(2) = 1 AND B%(11) = 10 AND F% = 6 AND P% = 3 THEN 250
    230 PRINT "FAIL"
    240 END
    250 PRINT "OK"
    260 END
    """;

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenLibraryIdioms_WhenOptimizedOrNot_ThenObservableOutputMatches(Dialect dialect) {
    var model = Binder.Bind(
      Parser.Parse(Lexer.Tokenize(_libraryProgram, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));

    var plain = new CodeGenerator(model) { Optimize = false };
    var plainImage = plain.EmitExecutable();
    Assert.That(plain.Errors, Is.Empty, "plain: " + string.Join("; ", plain.Errors));
    var optimized = new CodeGenerator(model) { Optimize = true, OptimizeSpeed = true };
    var optimizedImage = optimized.EmitExecutable();
    Assert.That(optimized.Errors, Is.Empty, "optimized: " + string.Join("; ", optimized.Errors));

    var expected = Cpu8086.Run(plainImage);
    var actual = Cpu8086.Run(optimizedImage);
    Assert.Multiple(() => {
      Assert.That(expected.ExitCode, Is.Zero);
      Assert.That(actual.ExitCode, Is.Zero);
      Assert.That(expected.Output.Trim(), Is.EqualTo("OK"));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
    });
  }
}
