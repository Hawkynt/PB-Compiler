using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #916: <c>RESTORE &lt;label&gt;</c> inside a SUB or FUNCTION names a label of the main program. The
/// DATA pool is program-wide and its labels are the main program's, so the binder must resolve a
/// <c>RESTORE</c> target there as well as among the procedure's own labels.
/// </summary>
[TestFixture]
public sealed class RestoreInProcedureTests {

  private const string _SOURCE = """
    DECLARE SUB ReadTable()
    DECLARE FUNCTION FirstOf() AS LONG
    SUB ReadTable()
      LOCAL a AS LONG, b AS LONG
      RESTORE Second
      READ a, b
      PRINT a; b
    END SUB
    FUNCTION FirstOf() AS LONG
      LOCAL a AS LONG
      RESTORE First
      READ a
      FirstOf = a
    END FUNCTION
    First:
    DATA 1, 2
    Second:
    DATA 3, 4
    CALL ReadTable
    PRINT FirstOf
    """;

  private const string _EXPECTED = " 3  4 \n 1 \n";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Restore_GivenAMainProgramLabelInsideAProcedure_ThenTheReadStartsThere(Dialect dialect, bool optimize) {
    var image = IssueProgram.Build(_SOURCE, dialect, optimize);
    Assert.That(Cpu8086.Run(image).Output.Replace("\r", ""), Is.EqualTo(_EXPECTED));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(DosBoxRunner.Normalize(_EXPECTED)));
  }

  [Test]
  public void Restore_GivenALabelNoScopeDefines_ThenItIsStillAnUndefinedLabel() {
    const string source = """
      SUB S()
        RESTORE Nowhere
      END SUB
      DATA 1
      CALL S
      """;
    var model = PowerBasic.Compiler.Semantics.Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors.Select(e => e.ToString()), Has.Some.Contains("undefined label Nowhere"));
  }
}
