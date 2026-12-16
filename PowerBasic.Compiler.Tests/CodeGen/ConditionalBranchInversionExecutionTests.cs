using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class ConditionalBranchInversionExecutionTests {

  private const string _SOURCE = """
    10 FOR I% = 0 TO 1
    20 IF I% = 0 THEN PRINT "first": PRINT "long arm" ELSE PRINT "second"
    30 PRINT "join"
    40 NEXT I%
    50 END
    """;

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_dialects))]
  public void Execute_GivenBothConditionOutcomes_WhenOptimized_ThenOutputMatchesFaithful(Dialect dialect) {
    var faithful = Cpu8086.Run(Compile(dialect, false));
    var optimized = Cpu8086.Run(Compile(dialect, true));
    Assert.Multiple(() => {
      Assert.That(faithful.ExitCode, Is.Zero);
      Assert.That(optimized.ExitCode, Is.Zero);
      Assert.That(faithful.Output.Replace("\r", "").Trim(),
        Is.EqualTo("first\nlong arm\njoin\nsecond\njoin"));
      Assert.That(optimized.Output, Is.EqualTo(faithful.Output));
    });
  }

  private static byte[] Compile(Dialect dialect, bool optimize) {
    var unit = Parser.Parse(Lexer.Tokenize(_SOURCE, "TEST.BAS", dialect), "TEST.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return exe;
  }
}
