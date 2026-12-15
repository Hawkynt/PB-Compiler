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

  private const string _reductionProgram = """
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

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  private static SemanticModel Bind(Dialect dialect) => Bind(dialect, _portableProgram);

  private static SemanticModel Bind(Dialect dialect, string source) {
    var model = Binder.Bind(
      Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect),
      dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  [TestCaseSource(nameof(_allDialects))]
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
    var generator = new CodeGenerator(Bind(dialect, _reductionProgram)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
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
}
