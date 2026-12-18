using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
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

  private const string _distributionProgram = """
    10 DIM A%(31), B%(31), C%(31), D%(31)
    20 FOR I% = 0 TO 31
    30 A%(I%) = I%
    40 B%(I%) = I% * 2
    50 NEXT I%
    60 FOR I% = 0 TO 31
    70 C%(I%) = A%(I%) + B%(I%)
    80 D%(I%) = I% * 4
    90 NEXT I%
    100 PRINT I%
    110 FOR I% = 0 TO 31
    120 PRINT C%(I%); D%(I%)
    130 NEXT I%
    140 END
    """;
  private const string _reductionProgram = """
    10 A% = 13
    20 FOR I% = 1 TO 64
    30 A% = A% + (I% XOR 7)
    40 NEXT I%
    50 PRINT A%; I%
    60 END
    """;
  private const string _generalReductionProgram = """
    10 S% = 7
    20 P% = 2
    30 M% = 99
    40 N% = -99
    50 A% = -1
    60 B% = 0
    70 X% = 0
    80 FOR I% = 1 TO 5
    90 S% = S% + I%
    100 P% = P% * I%
    110 IF I% < M% THEN M% = I%
    120 IF I% > N% THEN N% = I%
    130 A% = A% AND I%
    140 B% = B% OR I%
    150 X% = X% XOR I%
    160 NEXT I%
    170 PRINT S%
    180 PRINT P%
    190 PRINT M%
    200 PRINT N%
    210 PRINT A%
    220 PRINT B%
    230 PRINT X%
    240 END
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

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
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

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenIntegerReductions_ThenBothOptimizerModesAgree(Dialect dialect) {
    var faithful = ExecuteReductions(dialect, false);
    var optimized = ExecuteReductions(dialect, true);

    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(faithful.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "22", "240", "1", "5", "0", "7", "1" }));
    });
  }

  private static string ExecuteReductions(Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(dialect, _generalReductionProgram)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenSignedIntegerStr_WhenCompiledInEitherMode_ThenTheBytesAgree(Dialect dialect) {
    const string source = """
      10 OPEN "N.TXT" FOR OUTPUT AS #1
      20 PRINT #1, -32768
      30 PRINT #1, 0
      40 PRINT #1, 32767
      50 CLOSE #1
      60 OPEN "N.TXT" FOR INPUT AS #1
      70 FOR I% = 1 TO 3
      80 INPUT #1, N%
      90 PRINT "["; STR$(N%); "]"
      100 NEXT I%
      110 CLOSE #1
      120 END
      """;
    foreach (var optimize in new[] { false, true }) {
      var generator = new CodeGenerator(Bind(dialect, source)) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.Multiple(() => {
        Assert.That(run.ExitCode, Is.Zero, $"{dialect}, optimize={optimize}");
        Assert.That(run.Output.Replace("\r\n", "|"), Is.EqualTo("[-32768]|[ 0]|[ 32767]|"),
          $"{dialect}, optimize={optimize}");
      });
    }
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
  [Category("Slow")]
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
  public void Run_GivenArithmeticSeries_ThenSpeedAndFaithfulProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 S% = 7
      20 FOR I% = 1 TO 100
      30 S% = S% + I%
      40 NEXT I%
      50 PRINT S%
      60 PRINT I%
      70 END
      """;
    var baseline = new CodeGenerator(Bind(dialect, source)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, source)) { Optimize = true, OptimizeSpeed = true };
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
        .Select(line => line.Trim()).Where(line => line.Length != 0), Is.EqualTo(new[] { "5057", "101" }));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenExactTripCountBoundaries_ThenBothOptimizerModesPrintIdenticalOutput(Dialect dialect) {
    const string source = """
      10 FOR I% = 32760 TO 32765 STEP 3
      20 PRINT I%
      30 NEXT I%
      40 PRINT I%
      50 FOR J% = -32760 TO -32765 STEP -3
      60 PRINT J%
      70 NEXT J%
      80 PRINT J%
      90 FOR K% = 5 TO 1 STEP 2
      100 PRINT K%
      110 NEXT K%
      120 PRINT K%
      130 END
      """;
    var faithful = new CodeGenerator(Bind(dialect, source)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, source)) { Optimize = true };
    var before = Cpu8086.Run(faithful.EmitExecutable());
    var after = Cpu8086.Run(optimized.EmitExecutable());
    Assert.Multiple(() => {
      Assert.That(faithful.Errors, Is.Empty);
      Assert.That(optimized.Errors, Is.Empty);
      Assert.That(before.ExitCode, Is.Zero);
      Assert.That(after.ExitCode, Is.Zero);
      Assert.That(after.Output, Is.EqualTo(before.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenIndependentArrayAccesses_ThenBothOptimizerModesPreserveOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(3), B%(3)
      20 FOR I% = 0 TO 3
      30 A%(I%) = I% + 10
      40 NEXT I%
      50 T% = 0
      60 FOR I% = 0 TO 3
      70 B%(I%) = T% * 3
      80 T% = A%(I%)
      90 NEXT I%
      100 PRINT B%(0) + B%(1) + B%(2) + B%(3) + T%
      110 END
      """;

    string Observe(bool optimize, bool speed) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = speed };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var faithful = Observe(false, false);
    Assert.That(faithful.Trim(), Is.EqualTo("112"));
    Assert.That(Observe(true, false), Is.EqualTo(faithful));
    Assert.That(Observe(true, true), Is.EqualTo(faithful));
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenRectangularNest_ThenNativeModesPreserveOutputAndFinalCounters(Dialect dialect) {
    const string source = """
      10 DIM A%(31,31)
      20 FOR I% = 0 TO 31
      30 FOR J% = 0 TO 31
      40 A%(I%,J%) = I% + J%
      50 NEXT J%
      60 NEXT I%
      70 PRINT A%(31,31) + A%(1,2) + I% + J%
      80 END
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
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("129"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenDistributableArrays_ThenBothOptimizerModesPrintIdenticalOutput(Dialect dialect) {
    string RunMode(bool optimize) {
      var model = Binder.Bind(
        Parser.Parse(Lexer.Tokenize(_distributionProgram, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var expected = RunMode(false);
    Assert.That(RunMode(true), Is.EqualTo(expected));
    var numbers = expected.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse);
    Assert.That(numbers, Is.EqualTo(new[] { 32 }.Concat(Enumerable.Range(0, 32).SelectMany(i => new[] { 3 * i, 4 * i }))));
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenPortableLinearSearch_ThenBothModesAgreeWithTheOracle(Dialect dialect) {
    // The explicit assignments exercise runtime-initialized arrays as well as the search's
    // observable contract. The IR fixtures separately require actual constant-table recognition.
    const string source = """
      10 DIM A%(7)
      20 A%(0)=1:A%(1)=3:A%(2)=5:A%(3)=7
      30 A%(4)=9:A%(5)=11:A%(6)=13:A%(7)=15
      40 FOR K%=0 TO 16
      50 R%=-1:I%=0
      60 IF I%>7 THEN 100
      70 IF A%(I%)=K% THEN 90
      80 I%=I%+1:GOTO 60
      90 R%=I%
      100 PRINT R%
      110 NEXT K%
      120 END
      """;
    var faithful = ExecuteSearch(source, dialect, false);
    var optimized = ExecuteSearch(source, dialect, true);
    int[] keys = [1, 3, 5, 7, 9, 11, 13, 15];
    var expected = Enumerable.Range(0, 17).Select(key => Array.IndexOf(keys, key).ToString()).ToArray();

    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful), "optimizer must preserve raw output");
      Assert.That(faithful.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()),
        Is.EqualTo(expected), "each hit and miss must agree with the independent linear search");
    });
  }

  private static string ExecuteSearch(string source, Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(dialect, source)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenLargeReduction_ThenDosOutputIsIdenticalInBothOptimizationModes(Dialect dialect) {
    const string source = """
      10 A% = 7
      20 FOR I% = 1 TO 1024
      30 A% = A% + 1
      40 NEXT I%
      50 PRINT A%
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
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("1031"));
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

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenIndependentStringsAndSwap_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 A$ = "LEFT"
      20 B$ = "RIGHT"
      30 C$ = A$
      40 SWAP A$, B$
      50 PRINT A$; B$; C$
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
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("RIGHTLEFTLEFT"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenWordArrayCopy_ThenBothModesPreserveContentsAndCounter(Dialect dialect) {
    const string source = """
      10 DIM A%(100), B%(100)
      20 A%(3) = -12345
      30 A%(97) = 23456
      40 B%(2) = 17
      50 B%(98) = -19
      60 FOR I% = 3 TO 97
      70 B%(I%) = A%(I%)
      80 NEXT I%
      90 PRINT B%(2); B%(3); B%(50); B%(97); B%(98); I%
      100 END
      """;
    var baseline = new CodeGenerator(Bind(dialect, source)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, source)) { Optimize = true, OptimizeSpeed = true };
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
        Is.EqualTo(new[] { "17", "-12345", "0", "23456", "-19", "98" }));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
      Assert.That(optimized.BackendRoutedNames, Does.Contain("main"));
    });
    if (dialect == Dialect.Pb36) {
      var module = IrLowering.TryLowerModule(Bind(dialect, source));
      Assert.That(module, Is.Not.Null);
      IrMiddleEndPipeline.RunNativeModule(module!, optimize: true, optimizeForSpeed: true);
      Assert.That(module!.FindFunction("main")!.AllInstructions.OfType<IrCall>(),
        Has.Some.Matches<IrCall>(call => call.Callee is IrFunction { Name: "llvm.memcpy.p0.p0.i32" }
          && call.Args.ElementAt(2) is IrConstantInt { Value: 190 }),
        "the source-level copy must reach the production recognizer rather than merely execute correctly");
      Assert.That(optimizedImage.AsSpan().IndexOf(new byte[] { 0xF3, 0xA5 }), Is.GreaterThanOrEqualTo(0),
        "the 8086 runtime must use a word-wide repeated move");
    }
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenConditionalArrayRead_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(3)
      20 FOR I% = 1 TO 3
      30 A%(I%) = I% + 19
      40 NEXT I%
      50 S% = 0
      60 FOR I% = 1 TO 4
      70 IF I% < 4 THEN S% = S% + A%(I%)
      80 NEXT I%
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
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("63"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenBranchAndLoopStores_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(3)
      20 A%(2) = 10
      30 FOR I% = 1 TO 6
      40 IF I% < 4 THEN 70
      50 A%(1) = I% + 19
      60 GOTO 80
      70 A%(1) = I% + 9
      80 A%(3) = A%(2) + I%
      90 NEXT I%
      100 PRINT A%(1) + A%(3) + 1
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
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("42"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenAbsoluteValueArrayLoop_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(17)
      20 FOR I% = 0 TO 17
      30 A%(I%) = I% - 8
      40 NEXT I%
      50 FOR I% = 1 TO 15
      60 IF A%(I%) < 0 THEN A%(I%) = -A%(I%)
      70 NEXT I%
      80 PRINT I%
      90 FOR I% = 0 TO 17
      100 PRINT A%(I%)
      110 NEXT I%
      120 END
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
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
      Assert.That(baselineRun.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "16", "-8", "7", "6", "5", "4", "3", "2", "1", "0", "1", "2", "3", "4", "5", "6", "7", "8", "9" }));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Pipeline_GivenArrayTransform_WhenNative_ThenBothModesMatchSequentialOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(1025)
      20 DIM B%(1025)
      30 FOR I% = 1 TO 1025
      40 A%(I%) = I%
      50 NEXT I%
      60 FOR I% = 1 TO 1025
      70 B%(I%) = A%(I%) + 1
      80 NEXT I%
      90 PRINT B%(1) + B%(1025)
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
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("1028"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenSideEntries_WhenOptimizedForSpeed_ThenOutputMatchesFaithfulExecution(Dialect dialect) {
    const string source = """
      10 FOR I% = 1 TO 3
      20 IF I% = 2 THEN 50
      30 A% = I% + 10
      40 GOTO 60
      50 A% = I% + 20
      60 PRINT A%
      70 NEXT I%
      80 END
      """;
    var baseline = new CodeGenerator(Bind(dialect, source)) { Optimize = false };
    var speed = new CodeGenerator(Bind(dialect, source)) { Optimize = true, OptimizeSpeed = true };
    var baselineImage = baseline.EmitExecutable();
    var speedImage = speed.EmitExecutable();
    Assert.That(baseline.Errors, Is.Empty);
    Assert.That(speed.Errors, Is.Empty);

    var baselineRun = Cpu8086.Run(baselineImage);
    var speedRun = Cpu8086.Run(speedImage);
    Assert.Multiple(() => {
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(speedRun.ExitCode, Is.Zero);
      Assert.That(baselineRun.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "11", "22", "13" }));
      Assert.That(speedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenRepeatedCleanupPaths_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 FOR I% = 0 TO 2
      20 A% = I%
      30 B% = I% - 1
      40 IF A% = 0 THEN 100
      50 IF B% = 0 THEN 120
      60 PRINT "normal"
      70 GOTO 140
      100 PRINT "cleanup"
      110 GOTO 140
      120 PRINT "cleanup"
      130 GOTO 140
      140 NEXT I%
      150 END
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
      Assert.That(baselineRun.Output.Trim().Replace("\r\n", "|"), Is.EqualTo("cleanup|cleanup|normal"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenAdjacentIntegerStores_ThenBothOptimizerModesPreserveOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(3)
      20 A%(1) = -2
      30 A%(2) = 12345
      40 PRINT A%(1); A%(2); A%(3)
      50 END
      """;
    var baseline = new CodeGenerator(Bind(dialect, source)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, source)) { Optimize = true };
    var baselineRun = Cpu8086.Run(baseline.EmitExecutable());
    var optimizedRun = Cpu8086.Run(optimized.EmitExecutable());
    Assert.Multiple(() => {
      Assert.That(baseline.Errors, Is.Empty);
      Assert.That(optimized.Errors, Is.Empty);
      Assert.That(baselineRun.ExitCode, Is.Zero);
      Assert.That(optimizedRun.ExitCode, Is.Zero);
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
      Assert.That(optimizedRun.Output.Trim(), Is.EqualTo("-2  12345  0"));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenAChangingFloatAccumulator_ThenBothOptimizerModesPrintIdenticalBytes(Dialect dialect) {
    const string source = """
      10 READ N%
      20 A# = 10
      30 FOR I% = 1 TO N%
      40 A# = A# - 0.5
      50 NEXT I%
      60 PRINT A#
      70 END
      80 DATA 5
      """;

    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var baseline = Run(false);
    Assert.That(baseline.Trim(), Is.EqualTo("7.5"));
    Assert.That(Run(true), Is.EqualTo(baseline));
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenSmallConstantSet_ThenBothObjectivesMatchUnoptimizedOutput(Dialect dialect) {
    const string source = """
      10 FOR I% = 1 TO 10
      20 READ X%
      30 IF X% = 1 OR X% = 3 OR X% = 5 OR X% = 9 THEN PRINT "M" ELSE PRINT "N"
      40 NEXT I%
      50 DATA -1,0,1,2,3,5,8,9,10,33
      60 END
      """;
    string Run(bool optimize, bool size) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect),
        "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) {
        Optimize = optimize, OptimizeSpeed = optimize && !size, OptimizeSize = optimize && size,
      };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var expected = Run(optimize: false, size: false);
    Assert.Multiple(() => {
      Assert.That(expected.Split(['\r', '\n'], System.StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "N", "N", "M", "N", "M", "M", "N", "M", "N", "N" }));
      Assert.That(Run(optimize: true, size: true), Is.EqualTo(expected));
      Assert.That(Run(optimize: true, size: false), Is.EqualTo(expected));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenAccumulationWithManyLoads_ThenBothOptimizationModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(8)
      20 FOR I% = 1 TO 8
      30 A%(I%) = I%
      40 NEXT I%
      50 PRINT A%(1) + A%(2) + A%(3) + A%(4) + A%(5) + A%(6) + A%(7) + A%(8)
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
      Assert.That(baselineRun.Output.Trim(), Is.EqualTo("36"));
      Assert.That(optimizedRun.Output, Is.EqualTo(baselineRun.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenAnIntegerReduction_WhenOptimizerModesDiffer_ThenOutputIsByteIdentical(Dialect dialect) {
    var plain = RunReduction(dialect, _reductionProgram, optimize: false);
    var optimized = RunReduction(dialect, _reductionProgram, optimize: true);

    Assert.That(optimized, Is.EqualTo(plain));
    Assert.That(plain.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "2093", "65" }));
  }

  [Test]
  public void Run_GivenPentiumSpeed_WhenReductionIsOptimized_ThenOutputMatchesTheSerialProgram() {
    var plain = RunReduction(Dialect.Pb36, _reductionProgram, optimize: false);
    var optimized = RunReduction(Dialect.Pb36,
      "$CPU 80586\n$OPTIMIZE SPEED\n" + _reductionProgram, optimize: true);

    Assert.That(optimized, Is.EqualTo(plain));
  }

  private static string RunReduction(Dialect dialect, string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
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
  [Category("Slow")]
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

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenMixedPrecisionExpression_ThenBothOptimizerModesPrintTheSameBytes(Dialect dialect) {
    const string source = """
      10 FOR I% = -2 TO 2
      20 D# = (I% + .5#) * 2#
      30 PRINT D#
      40 D# = (16777216# + I%) - 16777216#
      50 PRINT D#
      60 NEXT I%
      70 END
      """;
    string Run(bool optimize) {
      var compiler = new CodeGenerator(Bind(dialect, source)) { Optimize = optimize };
      var image = compiler.EmitExecutable();
      Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
      Assert.That(compiler.BackendRoutedNames, Does.Contain("main"));
      var execution = Cpu8086.Run(image);
      Assert.That(execution.ExitCode, Is.Zero);
      return execution.Output;
    }

    var faithful = Run(false);
    var optimized = Run(true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(optimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "-3", "-2", "-1", "-1", "1", "0", "3", "1", "5", "2" }));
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
  [Category("Slow")]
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

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenStringAliasesAcrossBranches_ThenBothOptimizerModesPreserveValueSemantics(Dialect dialect) {
    const string program = """
      10 FOR I% = 1 TO 2
      20 A$ = "one"
      30 B$ = A$
      40 IF I% = 1 THEN 70
      50 A$ = A$ + "!"
      60 GOTO 80
      70 B$ = B$ + "!"
      80 PRINT A$; ":"; B$
      90 NEXT I%
      100 END
      """;

    var faithful = Execute(program, dialect, optimize: false);
    var optimized = Execute(program, dialect, optimize: true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful), "optimization must preserve the exact output");
      Assert.That(optimized.Replace("\r\n", "|"), Is.EqualTo("one:one!|one!:one|"));
    });
  }

  private static string Execute(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenReadsAndWritesAcrossCalls_ThenBothOptimizerModesAgree(Dialect dialect) {
    // BASICA/GW-BASIC have GOSUB instead of procedure definitions. Exercise their call-shaped
    // control-flow boundary without introducing syntax their language does not support.
    var source = DialectFacts.IsAvailable(LanguageFeature.Procedures, dialect)
      ? """
        DECLARE FUNCTION Twice%(v%)
        DECLARE SUB Bump(v%)
        DIM a%(3)
        a%(2) = 6
        PRINT a%(2)
        r% = Twice%(a%(2))
        PRINT a%(2) + r%
        CALL Bump(a%(2))
        PRINT a%(2)
        END

        FUNCTION Twice%(v%)
          Twice% = v% + v%
        END FUNCTION

        SUB Bump(v%)
          v% = v% + 1
        END SUB
        """
      : """
        10 DIM A%(3)
        20 A%(2) = 6
        30 PRINT A%(2)
        40 GOSUB 100
        50 PRINT A%(2) + R%
        60 GOSUB 200
        70 PRINT A%(2)
        80 END
        100 R% = A%(2) + A%(2)
        110 RETURN
        200 A%(2) = A%(2) + 1
        210 RETURN
        """;

    var faithful = Observe(source, dialect, optimize: false);
    var optimized = Observe(source, dialect, optimize: true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful), "output must agree byte for byte");
      Assert.That(optimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "6", "18", "7" }));
    });
  }

  private static string Observe(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenDistinctArrayStorage_WhenOptimizedOrFaithful_ThenOutputIsIdentical(Dialect dialect) {
    const string source = """
      10 DIM A%(3), B%(3)
      20 A%(1) = 7
      30 B%(1) = 9
      40 PRINT A%(1); B%(1)
      50 END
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
      Assert.That(string.Join(" ", faithful.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)),
        Is.EqualTo("7 9"));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenAffineInductionVariables_ThenBothOptimizerModesPrintIdenticalOutput(Dialect dialect) {
    const string source = """
      10 J% = 7
      20 K% = 17
      30 FOR I% = 0 TO 5
      40 PRINT J%; K%
      50 J% = J% + 3
      60 K% = K% - 1
      70 NEXT I%
      80 PRINT J%; K%
      90 END
      """;
    string Run(bool optimize) {
      var generator = new CodeGenerator(Bind(dialect, source)) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, $"codegen: {dialect}, optimize={optimize}");
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var unoptimized = Run(false);
    var optimized = Run(true);

    Assert.That(optimized, Is.EqualTo(unoptimized));
    Assert.That(optimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "7", "17", "10", "16", "13", "15", "16", "14",
        "19", "13", "22", "12", "25", "11" }));
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenBranchThroughPhi_ThenBothOptimizerModesPrintTheSameBytes(Dialect dialect) {
    const string source = """
      10 FOR I% = 0 TO 2
      20 IF I% = 0 THEN GOTO 50
      30 M% = 3
      40 GOTO 60
      50 M% = 1
      60 V% = M% + 2
      70 IF V% = 3 THEN GOTO 100
      80 PRINT "no"; V%
      90 GOTO 110
      100 PRINT "yes"; V%
      110 NEXT I%
      120 END
      """;

    string Execute(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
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
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(optimized, Does.Contain("yes").And.Contain("no"));
    });
  }

  // Line-numbered common subset, including the interpreter dialects. Values stay in range so the
  // historical dialects that trap integer overflow and those that wrap agree on this program.
  private const string _reassociationProgram = """
    10 FOR I% = 1 TO 3
    20 A% = I%
    30 B% = I% + 2
    40 C% = I% + 4
    50 PRINT (A% + B%) + C%
    60 PRINT A% + (B% + C%)
    70 PRINT 1 + (B% + A%)
    80 PRINT (A% + B%) + 1
    90 PRINT (A% * B%) * C%
    100 PRINT C% * (B% * A%)
    110 NEXT I%
    120 END
    """;

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenReassociatedIntegerChains_ThenBothOptimizerModesPrintIdenticalBytes(Dialect dialect) {
    string Run(bool optimize) {
      var model = Binder.Bind(
        Parser.Parse(Lexer.Tokenize(_reassociationProgram, "T.BAS", dialect), "T.BAS", dialect),
        dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var expected = Run(false);
    Assert.That(expected.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "9", "9", "5", "5", "15", "15", "12", "12", "7", "7", "48", "48",
        "15", "15", "9", "9", "105", "105" }));
    Assert.That(Run(true), Is.EqualTo(expected));
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenRuntimeTripCounts_ThenSpeedAndFaithfulOutputMatch(Dialect dialect) {
    const string source = """
      10 DATA 0,1,3,4,7,8,9,13
      20 FOR J% = 1 TO 8
      30 READ N%
      40 S% = 0
      50 FOR I% = 1 TO N%
      60 S% = S% + I%
      70 NEXT I%
      80 PRINT S%; I%
      90 NEXT J%
      100 END
      """;
    Cpu8086 Execute(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      return Cpu8086.Run(image);
    }
    var faithful = Execute(false);
    var speed = Execute(true);
    Assert.Multiple(() => {
      Assert.That(faithful.ExitCode, Is.Zero);
      Assert.That(speed.ExitCode, Is.Zero);
      Assert.That(speed.Output, Is.EqualTo(faithful.Output));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenVersionableGuards_ThenBothOptimizerModesPrintTheSameBytes(Dialect dialect) {
    const string source = """
      10 FOR X% = 127 TO 257 STEP 65
      20 IF X% < 256 THEN 40
      30 T% = 20: GOTO 50
      40 T% = 10
      50 P% = T% + X%
      60 IF X% < 128 THEN 90
      70 PRINT P% + 1
      80 GOTO 100
      90 PRINT P% - 1
      100 NEXT X%
      110 END
      """;

    string Observe(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var compiler = new CodeGenerator(model) { Optimize = optimize };
      var image = compiler.EmitExecutable();
      Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var unoptimized = Observe(false);
    var optimized = Observe(true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(unoptimized));
      Assert.That(unoptimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "136", "203", "278" }));
    });
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenPortableStridedArrayLoops_ThenBothOptimizationModesAgreeWithTheExpectedSum(Dialect dialect) {
    const string source = """
      10 DIM A%(6)
      20 N% = 6
      30 S% = 2
      40 FOR I% = 0 TO N% STEP S%
      50 A%(I%) = I% + 1
      60 NEXT I%
      70 T% = 0
      80 FOR I% = N% TO 0 STEP -S%
      90 T% = T% + A%(I%)
      100 NEXT I%
      110 PRINT T%
      120 END
      """;
    string Run(bool optimize) {
      var generator = new CodeGenerator(Bind(dialect, source)) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, $"{dialect}: " + string.Join("; ", generator.Errors));
      var cpu = Cpu8086.Run(image);
      Assert.That(cpu.ExitCode, Is.Zero);
      Assert.That(cpu.Output.Trim(), Is.EqualTo("16"), "1 + 3 + 5 + 7");
      return cpu.Output;
    }

    Assert.That(Run(true), Is.EqualTo(Run(false)));
  }

  // The common BASIC surface keeps this regression independent of dialect-specific declarations.
  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenSmallDomainArrays_WhenOptimized_ThenEveryElementRetainsItsValue(Dialect dialect) {
    const string source = """
      10 DIM A%(255), B%(255)
      20 FOR I% = 0 TO 8
      30 A%(I%) = I% AND 3
      40 B%(I%) = -(I% AND 7)
      50 NEXT I%
      60 A%(3) = 1
      70 B%(2) = -7
      80 FOR I% = 0 TO 9
      90 PRINT A%(I%); B%(I%)
      100 NEXT I%
      110 END
      """;

    var outputs = new List<string>();
    foreach (var optimize in new[] { false, true }) {
      var generator = new CodeGenerator(Bind(dialect, source)) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      outputs.Add(run.Output);
    }

    string[] expected = ["0", "0", "1", "-1", "2", "-7", "1", "-3", "0", "-4",
      "1", "-5", "2", "-6", "3", "-7", "0", "0", "0", "0"];
    Assert.Multiple(() => {
      Assert.That(outputs[1], Is.EqualTo(outputs[0]), "optimization must preserve the exact output");
      Assert.That(outputs[1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(expected));
    });
  }

  // The same finite-domain function is called at two dynamic sites in the portable BASIC subset.
  // This checks the executable path; LookupTableGenerationTests separately pins the IR rewrite.
  private const string _lookupProgram = """
    10 DEF FNTRANSFORM%(N%) = (((N% * 3 + 5) XOR 51) * 7 + 9) MOD 26 + 65
    20 FOR I% = 0 TO 15
    30 PRINT CHR$(FNTRANSFORM%(I%)); CHR$(FNTRANSFORM%(15 - I%));
    40 NEXT I%
    50 PRINT ""
    60 END
    """;

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenRepeatedBoundedFunctionCalls_ThenBothOptimizerModesPreserveOutput(Dialect dialect) {
    var faithful = RunLookupProgram(dialect, optimize: false);
    var optimized = RunLookupProgram(dialect, optimize: true);
    var expected = new string(Enumerable.Range(0, 16)
      .SelectMany(i => new[] { LookupCharacter(i), LookupCharacter(15 - i) }).ToArray());

    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful), "optimizer changed the output stream");
      Assert.That(faithful.TrimEnd('\r', '\n'), Is.EqualTo(expected), "independent arithmetic oracle");
    });
  }

  private static char LookupCharacter(int value) => (char)((((value * 3 + 5) ^ 51) * 7 + 9) % 26 + 65);

  private static string RunLookupProgram(Dialect dialect, bool optimize) {
    var model = Binder.Bind(
      Parser.Parse(Lexer.Tokenize(_lookupProgram, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenExactlyRepresentableFloatReductions_ThenBothOptimizerModesAgree(Dialect dialect) {
    const string source = """
      10 N% = 9
      20 S# = 3.5
      30 P# = 1.5
      40 FOR I% = 1 TO N%
      50 S# = S# + I%
      60 P# = P# * 2
      70 NEXT I%
      80 PRINT S#
      90 PRINT P#
      100 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var execution = Cpu8086.Run(image);
      Assert.That(execution.ExitCode, Is.Zero);
      return execution.Output;
    }

    var expected = Run(false);
    Assert.That(expected.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
      Is.EqualTo(new[] { "48.5", "768" }));
    Assert.That(Run(true), Is.EqualTo(expected));
  }

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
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

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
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
  [Category("Slow")]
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
  [Category("Slow")]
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
  [Category("Slow")]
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
  [Category("Slow")]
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
  [Category("Slow")]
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
  [Category("Slow")]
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
  [Category("Slow")]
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
  [Category("Slow")]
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
