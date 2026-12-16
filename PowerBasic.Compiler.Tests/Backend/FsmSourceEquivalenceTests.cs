using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0336 — compare source-visible state transitions under each optimization objective.</summary>
[TestFixture]
public sealed class FsmSourceEquivalenceTests {

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  private const string _PORTABLE = """
    10 S% = 0
    20 N% = 0
    30 FOR I% = 0 TO 255
    40 IF S% = 0 THEN 100
    50 IF I% < 224 THEN 200
    60 S% = 0
    70 GOTO 300
    100 IF I% < 32 THEN 200
    110 S% = 0
    120 GOTO 300
    200 S% = 1
    300 N% = N% + S%
    310 NEXT I%
    320 PRINT N%
    330 END
    """;

  private const string _BYTE_MACHINE = """
    DIM S AS BYTE
    DIM C AS BYTE
    DIM I AS INTEGER
    DIM N AS INTEGER
    S = 2
    N = 0
    FOR I = 0 TO 255
      C = I
      SELECT CASE S
        CASE 0
          SELECT CASE C
            CASE 0 TO 31
              S = 1
            CASE ELSE
              S = 0
          END SELECT
        CASE 1
          SELECT CASE C
            CASE 0 TO 63
              S = 1
            CASE ELSE
              S = 0
          END SELECT
        CASE ELSE
          S = 0
      END SELECT
      N = N + S
    NEXT I
    PRINT N
    END
    """;

  [TestCaseSource(nameof(_allDialects))]
  public void PortableMachine_GivenAnyDialect_ThenOptimizationPreservesItsOutput(Dialect dialect)
    => Compare(dialect, _PORTABLE, "224");

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void ByteMachine_GivenNestedStateDispatch_ThenOptimizationPreservesItsOutput(Dialect dialect)
    => Compare(dialect, _BYTE_MACHINE, "63");

  private static void Compare(Dialect dialect, string program, string expected) {
    var baseline = Run(dialect, program, optimize: false, speed: false);
    var balanced = Run(dialect, program, optimize: true, speed: false);
    var speed = Run(dialect, program, optimize: true, speed: true);
    Assert.Multiple(() => {
      Assert.That(baseline.Trim(), Is.EqualTo(expected), "independent expected transition count");
      Assert.That(balanced, Is.EqualTo(baseline));
      Assert.That(speed, Is.EqualTo(baseline));
    });
  }

  private static string Run(Dialect dialect, string program, bool optimize, bool speed) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(program, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = speed };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }
}
