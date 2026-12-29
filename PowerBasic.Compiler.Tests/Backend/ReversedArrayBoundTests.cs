using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #999: an upper bound below the lower one is error 9, for a DIM and a REDIM of every kind of
/// dynamic array. A plain REDIM has given the old array up by then, REDIM PRESERVE keeps it. Every
/// expected line was read off genuine PBC 3.50 under DOSBox-X.
/// </summary>
[TestFixture]
public sealed class ReversedArrayBoundTests {

  private const string _HEAD = """
    DEFINT A-Z
    DECLARE SUB Loc1(n%)
    DECLARE SUB Again(a%(), n%)
    DIM u AS SHARED LONG
    ON ERROR GOTO Note
    n = 1

    """;

  private const string _TAIL = """

    END
    Note:
    PRINT "err"; ERR;
    RESUME NEXT

    SUB Loc1(n%)
      DIM DYNAMIC q%(1 TO n%)
      u = 55
    END SUB

    SUB Again(a%(), n%)
      REDIM a%(1 TO n%)
    END SUB
    """;

  private static readonly (string Name, string Body, string Expected)[] _CASES = [
    ("DIM", "DIM DYNAMIC a%(2 TO n)\nu = 77: u = UBOUND(a%): PRINT u", "err 9 err 5  77 \n"),
    ("equal bounds", "REDIM a%(1 TO n)\nu = 77: u = UBOUND(a%): PRINT u", " 1 \n"),
    ("the second dimension", "REDIM m%(1 TO 3, 2 TO n)\nu = 77: u = UBOUND(m%, 1): PRINT u", "err 9 err 5  77 \n"),
    ("the first dimension", "REDIM k%(2 TO n, 1 TO 3)\nu = 77: u = UBOUND(k%, 1): PRINT u", "err 9 err 5  77 \n"),
    ("REDIM", "REDIM a%(1 TO 4)\nREDIM a%(1 TO n - 1)\nu = 77: u = UBOUND(a%): PRINT u", "err 9 err 5  77 \n"),
    ("PRESERVE", "REDIM p%(1 TO 4)\np%(1) = 5\nREDIM PRESERVE p%(1 TO n - 1)\nu = 77: u = UBOUND(p%): PRINT u;\nv = -1: v = p%(1): PRINT v", "err 9  4  5 \n"),
    ("PRESERVE of a fresh array", "REDIM PRESERVE f%(1 TO n - 1)\nu = 77: u = UBOUND(f%): PRINT u", "err 9 err 5  77 \n"),
    ("strings", "REDIM s$(1 TO 4)\ns$(1) = \"one\"\nREDIM s$(1 TO n - 1)\nu = 77: u = UBOUND(s$): PRINT u", "err 9 err 5  77 \n"),
    ("PRESERVE of strings", "REDIM t$(1 TO 4)\nt$(1) = \"one\"\nREDIM PRESERVE t$(1 TO n - 1)\nu = 77: u = UBOUND(t$): PRINT u;\nx$ = \"?\": x$ = t$(1): PRINT x$", "err 9  4 one\n"),
    ("HUGE", "DIM HUGE h%(1 TO n - 1)\nu = 77: u = UBOUND(h%): PRINT u", "err 9 err 5  77 \n"),
    ("ABSOLUTE", "DIM ABSOLUTE v%(1 TO n - 1) AT &HB800\nu = 77: u = UBOUND(v%): PRINT u", "err 9 err 5  77 \n"),
    ("the default lower bound", "REDIM z%(n - 2)\nu = 77: u = UBOUND(z%): PRINT u", "err 9 err 5  77 \n"),
    ("constant bounds", "REDIM a%(0 TO -1)\nu = 77: u = UBOUND(a%): PRINT u", "err 9 err 5  77 \n"),
    ("PRESERVE of a HUGE array", "DIM HUGE h%(1 TO 4)\nREDIM PRESERVE h%(1 TO n - 1)\nPRINT \"end\"", "err 9 end\n"),
    ("the memory of a string array", "REDIM s$(1 TO 4)\ns$(1) = STRING$(100, \"x\")\nREDIM s$(1 TO n - 1)\nREDIM s$(1 TO 2)\ns$(2) = \"ok\"\nPRINT LEN(s$(1)); s$(2)", "err 9  0 ok\n"),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from c in _CASES
       from dialect in new[] { Dialect.Pb35, Dialect.Pb36 }
       from optimize in new[] { false, true }
       select new TestCaseData(c.Body, c.Expected, dialect, optimize)
         .SetName($"Build_GivenReversedBounds_ThenError9({c.Name}, {dialect}, {optimize})");

  [TestCaseSource(nameof(Cases))]
  public void Build_GivenReversedBounds_ThenError9(string body, string expected, Dialect dialect, bool optimize)
    => Assert.That(Run(_HEAD + body + _TAIL, dialect, optimize), Is.EqualTo(expected));

  // where the program goes on after an error inside a procedure is #965, so only the error is asked
  [TestCase(false)]
  [TestCase(true)]
  public void Build_GivenReversedBoundsOfAProceduresOwnArray_ThenError9(bool optimize)
    => Assert.That(Run(_HEAD + "CALL Loc1(0)\nPRINT \"end\"" + _TAIL, Dialect.Pb35, optimize), Does.StartWith("err 9 ").And.EndWith("end\n"));

  // what the caller then sees of the array is a matter of the call being left by the error
  [TestCase(false)]
  [TestCase(true)]
  public void Build_GivenReversedBoundsOfAParameter_ThenError9(bool optimize)
    => Assert.That(Run(_HEAD + "REDIM a%(1 TO 4)\nCALL Again(a%(), 0)\nPRINT \"end\"" + _TAIL, Dialect.Pb35, optimize), Is.EqualTo("err 9 end\n"));

  private static string Run(string source, Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(source, dialect, optimize), new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, fault?.Message);
    return cpu.Output.Replace("\r\n", "\n");
  }
}
