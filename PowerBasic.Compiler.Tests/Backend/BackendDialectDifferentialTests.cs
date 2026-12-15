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
}
