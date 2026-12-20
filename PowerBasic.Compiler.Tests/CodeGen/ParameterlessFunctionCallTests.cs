using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// A parameterless FUNCTION's bare name assigned to a DWORD is a call in every dialect - genuine
/// PBC 3.50 prints the function's result. Only a delegate-typed target takes the address implicitly
/// (pb36); a DWORD target used to, which turned the call into a code pointer even under pb35.
/// </summary>
[TestFixture, Category("Slow")]
[NonParallelizable]
public sealed class ParameterlessFunctionCallTests {

  private static string Run(string source, Dialect dialect) {
    var tokens = Lexer.Tokenize(source, "TEST.BAS", dialect);
    var unit = Parser.Parse(tokens, "TEST.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return DosBoxRunner.Normalize(DosBoxRunner.Run(exe));
  }

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Execute_GivenParameterlessFunctionAssignedToDword_ThenItIsCalled(Dialect dialect) {
    const string source = """
      DECLARE FUNCTION Ticks() AS LONG
      DIM d AS DWORD
      d = Ticks
      PRINT d
      FUNCTION Ticks() AS LONG
        Ticks = 77
      END FUNCTION
      """;
    Assert.That(Run(source, dialect), Is.EqualTo(" 77\n"));
  }

  [Test]
  public void Execute_GivenProcedureNameAssignedToDelegate_ThenItsAddressIsTaken() {
    const string source = """
      DECLARE FUNCTION Ticks() AS LONG
      DIM f AS FUNCTION() AS LONG
      f = Ticks
      PRINT f()
      FUNCTION Ticks() AS LONG
        Ticks = 77
      END FUNCTION
      """;
    Assert.That(Run(source, Dialect.Pb36), Is.EqualTo(" 77\n"));
  }
}
