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

  // The proprietary differential lane covers the available historical toolchains. This check also
  // covers dialects for which no oracle is staged, comparing unoptimized and optimized output.
  private const string _floatDemotionProgram = """
    10 T! = 0
    20 FOR I! = 1 TO 10
    30 T! = T! + I!
    40 NEXT I!
    50 PRINT T!; CINT(I!)
    60 U# = 0
    70 FOR J% = 1 TO 3
    80 U# = U# + J%
    90 NEXT J%
    100 PRINT U#
    110 V! = 0
    120 FOR K% = 1 TO 4
    130 V! = V! + .5
    140 NEXT K%
    150 PRINT V!
    160 END
    """;

  [TestCaseSource(nameof(_allDialects))]
  public void FloatDemotion_GivenIntegralAndFractionalRecurrences_ThenBothOptimizerModesAgree(Dialect dialect) {
    var baseline = RunFloatDemotion(dialect, false);
    Assert.That(baseline, Is.Not.Empty);
    Assert.That(RunFloatDemotion(dialect, true), Is.EqualTo(baseline));
  }

  private static string RunFloatDemotion(Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(dialect, _floatDemotionProgram)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, $"{dialect}: " + string.Join("; ", generator.Errors));
    Assert.That(image, Is.Not.Empty);
    var result = Cpu8086.Run(image, exactFloatingPoint: true);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }

  [TestCase("80586")]
  [TestCase("80686")]
  public void Run_GivenSuperscalarSpeedTarget_ThenBothOptimizationModesProduceIdenticalOutput(string cpu) {
    var source = $"$CPU {cpu}\n$OPTIMIZE SPEED\n" + _portableProgram;
    var baseline = new CodeGenerator(Bind(Dialect.Pb36, source)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(Dialect.Pb36, source)) { Optimize = true };
    var baselineImage = baseline.EmitExecutable();
    var optimizedImage = optimized.EmitExecutable();

    Assert.That(baseline.Errors, Is.Empty, "baseline: " + string.Join("; ", baseline.Errors));
    Assert.That(optimized.Errors, Is.Empty, "optimized: " + string.Join("; ", optimized.Errors));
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
  public void Run_GivenShortAndLongLoops_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 3
      30 PRINT I%
      40 NEXT I%
      50 FOR I% = 1 TO 100
      60 A% = A% + I%
      70 NEXT I%
      80 PRINT A%
      90 END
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
      Assert.That(baselineRun.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim()), Is.EqualTo(new[] { "1", "2", "3", "5050" }));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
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

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Run_GivenRecursiveArguments_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      DECLARE FUNCTION Fact&(BYVAL n&)
      PRINT Fact&(5)
      PRINT Fact&(0)
      END
      FUNCTION Fact&(BYVAL n&)
        IF n& <= 1 THEN
          Fact& = 1
        ELSE
          Fact& = n& * Fact&(n& - 1)
        END IF
      END FUNCTION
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
      Assert.That(baselineRun.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "120", "1" }));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenGuardedVariableLoopLimit_ThenBothOptimizationModesAgree(Dialect dialect) {
    const string source = """
      10 DIM A%(3)
      20 S% = 0
      30 FOR N% = 0 TO 5
      40 IF N% > 3 THEN GOTO 80
      50 FOR I% = 0 TO N%
      60 A%(I%) = I% : S% = S% + A%(I%)
      70 NEXT I%
      80 NEXT N%
      90 PRINT S%
      100 END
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
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("10"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPathDependentValues_ThenBothOptimizationModesPrintTheSameBranches(Dialect dialect) {
    const string source = """
      10 FOR I% = 1 TO 2
      20 IF I% = 1 THEN 50
      30 X% = 100
      40 GOTO 60
      50 X% = 5
      60 IF X% < 50 THEN 90
      70 PRINT "high"
      80 GOTO 100
      90 PRINT "low"
      100 NEXT I%
      110 END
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
      Assert.That(baselineRun.Output.Replace("\r", "").Trim(), Is.EqualTo("low\nhigh"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenFactProvenRemainders_ThenBothModesPrintTheSameBytes(Dialect dialect) {
    const string source = """
      10 FOR I% = 1 TO 3
      20 READ N%
      30 PRINT ((N% AND 255) * 10) MOD 5; (((N% AND 255) * 10) + 2) MOD 5
      40 NEXT I%
      50 DATA 13, -6, 32767
      60 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var faithful = Run(false);
    var optimized = Run(true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(faithful.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "0", "2", "0", "2", "0", "2" }));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenRangeInvariantComparisons_ThenBothModesMatchTheExpectedOutput(Dialect dialect) {
    const string source = """
      10 FOR N% = 0 TO 7
      20 T% = (N% AND 7) * 10
      30 PRINT (T% = 24)
      40 PRINT (24 <> T%)
      50 PRINT (T% = 20)
      60 PRINT (T% < 71)
      70 NEXT N%
      80 END
      """;
    string Run(bool optimize) {
      var generator = new CodeGenerator(Bind(dialect, source)) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var faithful = Run(false);
    var optimized = Run(true);
    var expected = Enumerable.Range(0, 8).SelectMany(n => new[] { 0, -1, n == 2 ? -1 : 0, -1 });
    var actual = faithful.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse);
    Assert.Multiple(() => {
      Assert.That(actual, Is.EqualTo(expected));
      Assert.That(optimized, Is.EqualTo(faithful));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenComputedGoto_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 FOR I% = 1 TO 6
      20 READ X%
      30 ON X% GOTO 60, 70, 80, 90
      40 PRINT "z"
      50 GOTO 100
      60 PRINT "a": GOTO 100
      70 PRINT "b": GOTO 100
      80 PRINT "c": GOTO 100
      90 PRINT "d"
      100 NEXT I%
      110 DATA 0, 1, 2, 3, 4, 5
      120 END
      """;
    var baseline = new CodeGenerator(Bind(dialect, source)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, source)) { Optimize = true };
    var baselineImage = baseline.EmitExecutable();
    var optimizedImage = optimized.EmitExecutable();

    Assert.That(baseline.Errors, Is.Empty, string.Join("; ", baseline.Errors));
    Assert.That(optimized.Errors, Is.Empty, string.Join("; ", optimized.Errors));
    var baselineRun = Cpu8086.Run(baselineImage);
    var optimizedRun = Cpu8086.Run(optimizedImage);
    Assert.Multiple(() => {
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(optimizedRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output.Replace("\r\n", "\n").Trim(), Is.EqualTo("z\na\nb\nc\nd\nz"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenReciprocalSquareRoots_ThenBothOptimizerModesPrintTheSameValues(Dialect dialect) {
    const string source = """
      10 A! = 1
      20 B# = 1
      30 FOR I% = 1 TO 4
      40 X% = 8 * (1! / SQR(A!))
      50 Y% = 8 * (1# / SQR(B#))
      60 PRINT X%; Y%
      70 A! = A! * 4
      80 B# = B# * 4
      90 NEXT I%
      100 END
      """;

    string Execute(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var faithful = Execute(false);
    var optimized = Execute(true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful), "ordinary optimization must preserve the output byte for byte");
      Assert.That(faithful.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "8", "8", "4", "4", "2", "2", "1", "1" }));
    });
  }
}
