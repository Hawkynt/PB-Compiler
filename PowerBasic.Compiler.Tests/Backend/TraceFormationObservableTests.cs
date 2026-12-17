using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class TraceFormationObservableTests {

  private const string _SOURCE = """
    10 FOR I% = 1 TO 4
    20 IF I% < 3 THEN GOTO 50
    30 S% = S% - I%
    40 GOTO 60
    50 S% = S% + I%
    60 S% = S% AND 32767
    70 NEXT I%
    80 PRINT S%
    90 END
    """;

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Loop_GivenBothArmsAndASharedMask_ThenAllObjectivesPrintIdentically(Dialect dialect) {
    var faithful = Observe(dialect, optimize: false, speed: false);
    var balanced = Observe(dialect, optimize: true, speed: false);
    var speed = Observe(dialect, optimize: true, speed: true);

    Assert.Multiple(() => {
      Assert.That(faithful.Trim(), Is.EqualTo("32764"));
      Assert.That(balanced, Is.EqualTo(faithful));
      Assert.That(speed, Is.EqualTo(faithful));
    });
  }

  private static string Observe(Dialect dialect, bool optimize, bool speed) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "TRACE.BAS", dialect),
      "TRACE.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = speed };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var cpu = Cpu8086.Run(image);
    Assert.That(cpu.ExitCode, Is.Zero);
    return cpu.Output;
  }
}
