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

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenStringFillLoops_WhenOptimizedAndFaithful_ThenEveryLogicalPrefixIsPrinted(Dialect dialect) {
    const string source = """
      10 FOR I% = 65 TO 68
      20 PRINT STRING$(2, I%);
      30 NEXT I%
      40 PRINT "|"
      50 FOR I% = 4 TO 1 STEP -1
      60 PRINT STRING$(I%, 88);
      70 NEXT I%
      80 PRINT "|"
      90 FOR I% = 0 TO 4
      100 PRINT STRING$(I%, 89);
      110 NEXT I%
      120 PRINT "|"
      130 FOR I% = -11 TO -9
      140 PRINT STR$(I%);
      150 NEXT I%
      160 PRINT "|"
      170 FOR I% = 8 TO 11
      180 PRINT STR$(I%);
      190 NEXT I%
      200 PRINT "|"
      210 FOR I% = 8 TO 11
      220 S$ = "row " + STR$(I%)
      230 PRINT S$
      240 NEXT I%
      250 END
      """;
    foreach (var optimize in new[] { false, true }) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Output.Replace("\r\n", "\n"), Is.EqualTo("AABBCCDD|\nXXXXXXXXXX|\nYYYYYYYYYY|\n-11-10-9|\n 8 9 10 11|\nrow  8\nrow  9\nrow  10\nrow  11\n"));
    }
  }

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

    var plain = new CodeGenerator(Bind(dialect)) { Optimize = false };
    var plainImage = plain.EmitExecutable();
    Assert.That(plain.Errors, Is.Empty, "unoptimized: " + string.Join("; ", plain.Errors));
    Assert.That(plain.BackendRoutedNames, Does.Contain("main"));

    var plainRun = Cpu8086.Run(plainImage);
    var routedRun = Cpu8086.Run(routedImage);
    Assert.Multiple(() => {
      Assert.That(routedRun.ExitCode, Is.Zero);
      Assert.That(routedRun.Output.Trim(), Is.EqualTo("42"));
      Assert.That(plainRun.ExitCode, Is.Zero);
      Assert.That(routedRun.Output, Is.EqualTo(plainRun.Output));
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
  public void Run_GivenPortableArrayFill_WhenOptimizedAndFaithful_ThenBothPrintTheCompleteSum(Dialect dialect) {
    const string source = """
      10 DIM A%(7)
      20 FOR I% = 0 TO 3
      30 A%(I%) = I% + 1
      40 A%(7 - I%) = 8 - I%
      50 NEXT I%
      60 S% = 0
      70 FOR I% = 0 TO 7
      80 S% = S% + A%(I%)
      90 NEXT I%
      100 PRINT S%
      110 END
      """;
    string? faithful = null;
    foreach (var optimize in new[] { false, true }) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Output.Trim(), Is.EqualTo("36"));
      if (optimize)
        Assert.That(run.Output, Is.EqualTo(faithful), "byte-identical console output");
      else
        faithful = run.Output;
    }
  }

  [TestCase("DIM")]
  [TestCase("REDIM")]
  public void Run_GivenStridedAndPartialFills_WhenOptimizedAndFaithful_ThenBothPreserveZeros(string declaration) {
    var source = $"""
      {declaration} a%(0 TO 7)
      FOR i% = 0 TO 6 STEP 2
        a%(i%) = i% + 1
        a%(i% + 1) = i% + 2
      NEXT i%
      DIM s%
      FOR i% = 0 TO 7
        s% = s% + a%(i%)
      NEXT i%
      PRINT s%
      {declaration} b%(0 TO 7)
      FOR i% = 0 TO 6 STEP 2
        b%(i%) = 9
      NEXT i%
      PRINT b%(7)
      END
      """;
    string? faithful = null;
    foreach (var optimize in new[] { false, true }) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
        Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[] { "36", "0" }));
      if (optimize)
        Assert.That(run.Output, Is.EqualTo(faithful));
      else
        faithful = run.Output;
    }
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

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenWordConditionals_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(11), B%(11), C%(11)
      20 N% = 7
      30 FOR I% = 1 TO 11
      40 A%(I%) = I% - 6
      50 B%(I%) = 6 - I%
      60 NEXT I%
      70 FOR I% = 1 TO 11
      80 IF A%(I%) > B%(I%) THEN C%(I%) = A%(I%) ELSE C%(I%) = B%(I%)
      90 IF A%(I%) < 0 THEN A%(I%) = -A%(I%)
      100 IF A%(I%) = 2 THEN N% = N% + 1
      110 NEXT I%
      120 FOR I% = 1 TO 11
      130 PRINT A%(I%); C%(I%)
      140 NEXT I%
      150 PRINT N%
      160 END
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
      Assert.That(baselineRun.Output.Trim(), Does.EndWith("9"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }
}
