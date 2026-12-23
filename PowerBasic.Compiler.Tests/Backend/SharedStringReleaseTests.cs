using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #919: a SHARED string assigned inside a procedure must release the value it replaces. Its cell
/// is a zeroed module global rather than a frame slot, and only frame slots released their old handle,
/// so every call leaked one value and the program died with OUT OF STRING SPACE.
/// </summary>
[TestFixture]
public sealed class SharedStringReleaseTests {

  private const string _SOURCE = """
    DECLARE SUB SetText(BYVAL n AS LONG)
    DECLARE SUB Keep(BYVAL n AS LONG)
    DIM t AS SHARED STRING
    SUB SetText(BYVAL n AS LONG)
      t = CHR$(65 + n MOD 26) + SPACE$(99)
    END SUB
    SUB Keep(BYVAL n AS LONG)
      STATIC k AS STRING
      k = SPACE$(99) + CHR$(65 + n MOD 26)
      IF n = 5000 THEN PRINT "k"; LEN(k); RIGHT$(k, 1)
    END SUB
    DIM i AS LONG
    ON ERROR GOTO Trap
    FOR i = 1 TO 5000
      CALL SetText(i)
      CALL Keep(i)
      t = t + ""
    NEXT i
    PRINT "ok"; LEN(t); LEFT$(t, 1)
    END
    Trap:
    PRINT "error"; ERR; "at"; i
    END
    """;

  // 5000 MOD 26 = 8, so both strings end on the ninth letter
  private const string _EXPECTED = "k 100 I\nok 100 I\n";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Assign_GivenASharedOrStaticStringInAProcedure_ThenTheOldValueIsReleased(Dialect dialect, bool optimize) {
    var image = IssueProgram.Build(_SOURCE, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 200_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(cpu.Output.Replace("\r", ""), Is.EqualTo(_EXPECTED));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(DosBoxRunner.Normalize(_EXPECTED)));
  }
}
