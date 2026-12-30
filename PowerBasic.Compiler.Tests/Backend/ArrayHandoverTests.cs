using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #1003: an array parameter a procedure erases or resizes before an error leaves it is changed in
/// the caller too. The caller kept the description it had passed, and with it the address of a block that
/// had been freed.
/// </summary>
[TestFixture]
public sealed class ArrayHandoverTests {

  private const string _HEAD = """
    DEFINT A-Z
    DECLARE SUB EraseIt(a%())
    DECLARE SUB GrowIt(a%())
    DECLARE SUB PassOn(a%())
    DECLARE SUB Resize(a%())
    DECLARE SUB FillAll(s$())
    DECLARE SUB OwnerOf(k%)
    DECLARE SUB LeaveFar(a%())
    DIM u AS LONG

    """;

  private const string _TAIL = """

    END
    Note:
    PRINT "err"; ERR;
    RESUME NEXT
    Skip1:
    PRINT "jump"; ERR;
    RESUME Over1
    Over1:
    PRINT UBOUND(b%)
    END

    SUB EraseIt(a%())
      ERASE a%
      ERROR 70
    END SUB

    SUB GrowIt(a%())
      REDIM a%(1 TO 9)
      a%(9) = 99
      ERROR 71
    END SUB

    SUB PassOn(a%())
      LOCAL own$
      own$ = "x"
      CALL GrowIt(a%())
    END SUB

    SUB Resize(a%())
      REDIM a%(1 TO 6)
    END SUB

    SUB FillAll(s$())
      LOCAL i%
      REDIM s$(1 TO 8)
      FOR i% = 1 TO 8
        s$(i%) = STRING$(100, 65 + i%)
      NEXT
      ERROR 72
    END SUB

    SUB OwnerOf(k%)
      LOCAL mine$()
      REDIM mine$(1 TO 3)
      mine$(1) = STRING$(50, "m")
      CALL FillAll(mine$())
    END SUB

    SUB LeaveFar(a%())
      REDIM a%(1 TO 7)
      EXIT FAR
    END SUB
    """;

  private static readonly (string Name, string Body, string Expected, bool Pb35)[] _CASES = [
    ("ERASE", "ON ERROR GOTO Note\nREDIM b%(1 TO 4)\nCALL EraseIt(b%())\nu = 77: u = UBOUND(b%): PRINT u", "err 70 err 5  77 \n", true),
    ("REDIM", "ON ERROR GOTO Note\nREDIM b%(1 TO 4)\nCALL GrowIt(b%())\nPRINT UBOUND(b%); b%(9)", "err 71  9  99 \n", true),
    ("REDIM through a second procedure", "ON ERROR GOTO Note\nREDIM b%(1 TO 4)\nCALL PassOn(b%())\nPRINT UBOUND(b%); b%(9)", "err 71  9  99 \n", true),
    ("RESUME label", "ON ERROR GOTO Skip1\nREDIM b%(1 TO 4)\nCALL GrowIt(b%())\nPRINT \"no\"", "jump 71  9 \n", true),
    ("ON ERROR RESUME NEXT", "ON ERROR RESUME NEXT\nREDIM b%(1 TO 4)\nCALL GrowIt(b%())\nPRINT ERR; UBOUND(b%); b%(9)", " 71  9  99 \n", true),
    ("EXIT FAR", "REDIM b%(1 TO 4)\nEXIT FAR AT Over1\nCALL LeaveFar(b%())\nPRINT \"no\"", " 7 \n", true),
    ("a call that returns before the error", "ON ERROR GOTO Note\nREDIM b%(1 TO 4)\nCALL Resize(b%())\nREDIM b%(1 TO 2)\nERROR 80\nPRINT UBOUND(b%)", "err 80  2 \n", true),
    ("two arrays", "ON ERROR GOTO Note\nREDIM b%(1 TO 4)\nREDIM c%(1 TO 5)\nCALL GrowIt(c%())\nCALL Resize(b%())\nPRINT UBOUND(b%); UBOUND(c%); c%(9)", "err 71  6  9  99 \n", true),
    ("an owner the error leaves too", "REDIM b%(1 TO 1)\nm& = FRE(\"\")\nFOR i% = 1 TO 200\nON ERROR GOTO Hush\nCALL OwnerOf(i%)\nNEXT\nPRINT \"used\"; m& - FRE(\"\")\nEND\nHush:\nRESUME NEXT", "used 0 \n", true),
    ("TRY", "REDIM b%(1 TO 4)\nTRY\nCALL GrowIt(b%())\nCATCH\nPRINT ERR;\nEND TRY\nPRINT UBOUND(b%); b%(9)", " 71  9  99 \n", false),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from c in _CASES
       from dialect in c.Pb35 ? new[] { Dialect.Pb35, Dialect.Pb36 } : [Dialect.Pb36]
       from optimize in new[] { false, true }
       select new TestCaseData(c.Body, c.Expected, dialect, optimize)
         .SetName($"Build_GivenAnErrorOutOfACall_ThenTheCallerSeesTheArray({c.Name}, {dialect}, {optimize})");

  [TestCaseSource(nameof(Cases))]
  public void Build_GivenAnErrorOutOfACall_ThenTheCallerSeesTheArray(string body, string expected, Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(_HEAD + body + _TAIL, dialect, optimize), new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(cpu.Output.Replace("\r\n", "\n"), Is.EqualTo(expected));
  }
}
