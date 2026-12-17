using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class FixedPointForExecutionTests {

  private const string _SOURCE = """
    10 FOR T! = 0 TO 1 STEP .25
    20 PRINT T!
    30 NEXT T!
    40 PRINT T!
    50 FOR D# = 1 TO -.125 STEP -.25
    60 PRINT D#
    70 NEXT D#
    80 PRINT D#
    90 FOR T! = 2 TO 1 STEP .25
    100 PRINT T!
    110 NEXT T!
    120 PRINT T!
    130 END
    """;

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_dialects))]
  [Category("Slow")]
  public void Execute_GivenBinaryGridLoops_ThenBothOptimizerModesPreserveOutput(Dialect dialect) {
    string Run(bool optimize, bool speed) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "T.BAS", dialect),
        "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = speed };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      var cpu = Cpu8086.Run(image);
      Assert.That(cpu.ExitCode, Is.Zero);
      return cpu.Output;
    }

    var expected = Run(false, false);
    Assert.That(expected.Split('\n', StringSplitOptions.RemoveEmptyEntries), Has.Length.EqualTo(13));
    Assert.That(Run(true, false), Is.EqualTo(expected));
    Assert.That(Run(true, true), Is.EqualTo(expected));
  }
}
