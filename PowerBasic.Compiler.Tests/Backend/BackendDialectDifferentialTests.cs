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

  private static SemanticModel Bind(Dialect dialect) => Bind(dialect, _portableProgram);

  private static SemanticModel Bind(Dialect dialect, string source) {
    var model = Binder.Bind(
      Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect),
      dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  [TestCaseSource(nameof(_allDialects))]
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

    var routedRun = Cpu8086.Run(routedImage);
    Assert.Multiple(() => {
      Assert.That(routedRun.ExitCode, Is.Zero);
      Assert.That(routedRun.Output.Trim(), Is.EqualTo("42"));
    });
  }
}
