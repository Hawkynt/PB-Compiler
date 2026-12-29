using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #995: <c>LBOUND</c> and <c>UBOUND</c> of a dynamic array without storage raise error 5, and the
/// assignment they stand in does not happen. Every expected line was read off genuine PBC 3.50 under
/// DOSBox-X: an array erased in place, by a SUB it was passed to and as a parameter, a string array, the
/// second dimension, a HUGE and an ABSOLUTE array, and one that was never dimensioned.
/// </summary>
[TestFixture]
public sealed class ErasedArrayBoundTests {

  private const string _HEAD = """
    DEFINT A-Z
    DECLARE SUB Zap(a%())
    DECLARE SUB Ask(a%())
    DECLARE SUB Bare()
    DIM u AS SHARED LONG
    ON ERROR GOTO Note
    u = 77

    """;

  private const string _TAIL = """

    END
    Note:
    PRINT "err"; ERR
    RESUME NEXT

    SUB Zap(a%())
      ERASE a%
    END SUB

    SUB Ask(a%())
      u = UBOUND(a%)
    END SUB

    SUB Bare
      LOCAL q%()
      u = UBOUND(q%)
    END SUB
    """;

  private static readonly (string Name, string Body, string Expected)[] _CASES = [
    ("live", "DIM DYNAMIC a%(2 TO 9)\nPRINT LBOUND(a%); UBOUND(a%)", " 2  9 \n"),
    ("one element", "DIM DYNAMIC a%(-3 TO -3)\nPRINT LBOUND(a%); UBOUND(a%)", "-3 -3 \n"),
    ("upper", "DIM DYNAMIC a%(2 TO 9)\nERASE a%\nu = UBOUND(a%)\nPRINT u", "err 5 \n 77 \n"),
    ("lower", "DIM DYNAMIC a%(2 TO 9)\nERASE a%\nu = LBOUND(a%)\nPRINT u", "err 5 \n 77 \n"),
    ("string", "DIM DYNAMIC s$(1 TO 4)\nERASE s$\nu = LBOUND(s$)\nPRINT u", "err 5 \n 77 \n"),
    ("second dimension", "DIM DYNAMIC m%(1 TO 3, 4 TO 8)\nPRINT UBOUND(m%, 2)\nERASE m%\nu = UBOUND(m%, 2)\nPRINT u", " 8 \nerr 5 \n 77 \n"),
    ("erased by a SUB", "DIM DYNAMIC a%(2 TO 9)\nCALL Zap(a%())\nu = UBOUND(a%)\nPRINT u", "err 5 \n 77 \n"),
    ("asked by a SUB", "DIM DYNAMIC a%(2 TO 9)\nERASE a%\nCALL Ask(a%())\nPRINT u", "err 5 \n 77 \n"),
    ("REDIM after the ERASE", "DIM DYNAMIC a%(2 TO 9)\nERASE a%\nREDIM a%(3 TO 5)\nPRINT LBOUND(a%); UBOUND(a%)", " 3  5 \n"),
    ("never dimensioned", "CALL Bare\nPRINT u", "err 5 \n 77 \n"),
    ("static", "DIM STATIC f%(2 TO 6)\nERASE f%\nPRINT UBOUND(f%)", " 6 \n"),
    ("huge", "DIM HUGE h%(1 TO 7)\nPRINT UBOUND(h%)\nERASE h%\nu = UBOUND(h%)\nPRINT u", " 7 \nerr 5 \n 77 \n"),
    ("absolute", "DIM ABSOLUTE v%(3 TO 6) AT &HB800\nPRINT UBOUND(v%)\nERASE v%\nu = UBOUND(v%)\nPRINT u", " 6 \nerr 5 \n 77 \n"),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from c in _CASES
       from dialect in new[] { Dialect.Pb35, Dialect.Pb36 }
       from optimize in new[] { false, true }
       select new TestCaseData(c.Body, c.Expected, dialect, optimize)
         .SetName($"Build_GivenABoundOfAnArray_ThenOneWithoutStorageRaisesError5({c.Name}, {dialect}, {optimize})");

  [TestCaseSource(nameof(Cases))]
  public void Build_GivenABoundOfAnArray_ThenOneWithoutStorageRaisesError5(string body, string expected, Dialect dialect, bool optimize)
    => Assert.That(Run(_HEAD + body + _TAIL, dialect, optimize), Is.EqualTo(expected));

  [TestCase(false)]
  [TestCase(true)]
  public void Build_GivenAnErasedArrayAndNoHandler_ThenTheProgramEndsAtTheBound(bool optimize) {
    var output = Run("DIM DYNAMIC a%(2 TO 9)\nERASE a%\nPRINT \"before\"\nPRINT UBOUND(a%)\nPRINT \"after\"\n", Dialect.Pb35, optimize);
    Assert.That(output, Does.StartWith("before\n").And.Not.Contain("after"));
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(source, dialect, optimize), new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, fault?.Message);
    return cpu.Output.Replace("\r\n", "\n");
  }
}
