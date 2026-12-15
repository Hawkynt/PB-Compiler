using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture, Category("Slow")]
public sealed class ConditionalBranchInversionExecutionTests {

  private const string _SOURCE = """
    FOR i% = 0 TO 1
      IF i% = 0 THEN
        PRINT "first"
        PRINT "long arm"
      ELSE
        PRINT "second"
      END IF
      PRINT "join"
    NEXT i%
    END
    """;

  [TestCase(Dialect.Tb10)]
  [TestCase(Dialect.Tb11)]
  [TestCase(Dialect.Pb21)]
  [TestCase(Dialect.Pb30)]
  [TestCase(Dialect.Pb32)]
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  [TestCase(Dialect.Qb10)]
  [TestCase(Dialect.Qb45)]
  [TestCase(Dialect.Pds70)]
  [TestCase(Dialect.Pds71)]
  public void Execute_GivenBothConditionOutcomes_WhenOptimized_ThenOutputMatchesFaithful(Dialect dialect) {
    var faithful = DosBoxRunner.Normalize(DosBoxRunner.Run(Compile(dialect, false)));
    var optimized = DosBoxRunner.Normalize(DosBoxRunner.Run(Compile(dialect, true)));
    Assert.That(faithful, Does.Contain("first"));
    Assert.That(faithful, Does.Contain("second"));
    Assert.That(optimized, Is.EqualTo(faithful));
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
