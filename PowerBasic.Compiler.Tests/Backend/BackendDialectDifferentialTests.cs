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

  private static readonly Dialect[] _longDialects = _allDialects
    .Where(dialect => DialectFacts.IsAvailable(LanguageFeature.LongType, dialect)).ToArray();

  private const string _narrowingProgram = """
    10 DIM A&(63)
    20 A&(0) = -32769
    30 A&(1) = -32768
    40 A&(2) = -1
    50 A&(3) = 0
    60 A&(4) = 1
    70 A&(5) = 32767
    80 A&(6) = 32768
    90 A&(7) = 65536
    100 FOR I% = 0 TO 63
    110 P& = A&(I%) * 101
    120 PRINT P&
    130 NEXT I%
    140 END
    """;

  [TestCaseSource(nameof(_longDialects))]
  public void Run_GivenWideArrayElements_ThenSpeedAndGenericProductsAgree(Dialect dialect) {
    string Execute(bool optimize, bool speed) {
      var model = Binder.Bind(
        Parser.Parse(Lexer.Tokenize(_narrowingProgram, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = speed };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "emit: " + string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var baseline = Execute(false, false);
    Assert.That(Execute(true, false), Is.EqualTo(baseline));
    Assert.That(Execute(true, true), Is.EqualTo(baseline));

    long[] input = [-32769, -32768, -1, 0, 1, 32767, 32768, 65536];
    var expected = input.Select(value => value * 101).Concat(Enumerable.Repeat(0L, 56));
    var values = baseline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
      .Select(value => long.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
    Assert.That(values, Is.EqualTo(expected));
  }
}
