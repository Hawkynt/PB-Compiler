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
}
