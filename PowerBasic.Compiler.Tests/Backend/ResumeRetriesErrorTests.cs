using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #989: <c>RESUME</c> retries the ERROR statement and not the IF in front of it, and
/// <c>RESUME NEXT</c> goes on behind the ERROR, on the same line if there is more of it. The expected
/// text is what genuine PBC 3.50 writes for this program (docs/QUIRKS.md).
/// </summary>
[TestFixture]
public sealed class ResumeRetriesErrorTests {

  private const string _SOURCE = """
    DIM tries AS LONG
    ON ERROR GOTO Again
    IF tries < 1 THEN ERROR 5: PRINT "same line"
    tries = 0
    IF tries < 1 THEN
      ERROR 5
      PRINT "in block"
    END IF
    END
    Again:
    tries = tries + 1
    PRINT "again"; tries
    IF tries > 2 THEN RESUME NEXT
    RESUME
    """;

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Resume_GivenAnErrorBehindAnIf_ThenTheConditionIsNotTestedAgain(Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(_SOURCE, dialect, optimize), new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(cpu.Output.Replace("\r", ""), Is.EqualTo(
      "again 1 \nagain 2 \nagain 3 \nsame line\nagain 1 \nagain 2 \nagain 3 \nin block\n"));
  }
}
