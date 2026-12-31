using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #984: an error a caller handles, and <c>EXIT FAR</c>, leave the procedures in between without
/// running their return path, and their strings and arrays stayed allocated. PBC 3.50 releases them.
/// Genuine PBC 3.50 reports 0 bytes of string space used after 1000 rounds each of a local string, a
/// dynamic string array, a BYVAL string, a function result and an EXIT FAR.
/// <c>RESUME label</c> is what gives the frames up; <c>RESUME NEXT</c> goes back into the procedure (#965).
/// Every case runs more rounds than the 64 KiB heaps could hold if one round leaked, and checks a
/// string and an array of the module that a release of the wrong cell would damage.
/// </summary>
[TestFixture]
public sealed class UnwindReleaseTests {

  private const int _ROUNDS = 600;

  private static string Program(string call, string procedures, string resume = "RESUME Again") => $"""
    DECLARE SUB Work(BYVAL n AS LONG)
    DIM k AS LONG, hits AS LONG, keep AS STRING
    DIM DYNAMIC held(0 TO 9) AS STRING
    keep = "keep" + STR$(1)
    held(9) = "held" + STR$(2)
    ON ERROR GOTO Trap
    FOR k = 1 TO {_ROUNDS}
      {call}
      Again:
    NEXT k
    PRINT "done"; hits; keep; held(9)
    END
    Trap:
    hits = hits + 1
    {resume}

    {procedures}
    """;

  private const string _CALL = "CALL Work(k)";

  private static IEnumerable<TestCaseData> Cases() {
    TestCaseData Case(string name, string procedures, string call = _CALL, int hits = _ROUNDS, string resume = "RESUME Again")
      => new TestCaseData(Program(call, procedures, resume), hits).SetArgDisplayNames(name);

    yield return Case("numeric array", """
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 255) AS DWORD
        a(0) = n
        ERROR 5
      END SUB
      """);
    yield return Case("array never dimensioned before the error", """
      SUB Work(BYVAL n AS LONG)
        IF n > 0 THEN ERROR 5
        DIM DYNAMIC a(0 TO 255) AS DWORD
        a(0) = n
      END SUB
      """);
    // #1009: a record's words are zeroed only where the frame may read them unwritten, so these run
    // where Junk has just left its own words: an error before a cell's first write, or between its first
    // and second, must leave nothing behind and release nothing it did not make
    const string junk = """
      DECLARE SUB Junk(BYVAL n AS LONG)
      SUB Junk(BYVAL n AS LONG)
        DIM j(0 TO 31) AS INTEGER, i AS LONG, sum AS LONG
        FOR i = 0 TO 31
          j(i) = n + &H5A5A + i
        NEXT i
        FOR i = 0 TO 31
          sum = sum + j(i)
        NEXT i
        IF sum = 0 THEN PRINT "never"
      END SUB
      """;
    const string afterJunk = "CALL Junk(k)\n  CALL Work(k)";
    yield return Case("error before the cells' first write, over a used stack", junk + "\n" + """
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING
        DIM DYNAMIC a(0 TO 255) AS DWORD
        IF n > 0 THEN ERROR 5
        t = STRING$(200, "w") + STR$(n)
        a(0) = LEN(t)
        PRINT t; a(0)
      END SUB
      """, afterJunk);
    yield return Case("error between a string's first and second write", junk + "\n" + """
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING
        t = STRING$(200, "1") + STR$(n)
        IF LEN(t) > 0 THEN ERROR 5
        t = STRING$(200, "2") + STR$(n)
        PRINT t
      END SUB
      """, afterJunk);
    yield return Case("error between an array's first and second REDIM", junk + "\n" + """
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 1) AS LONG
        DIM DYNAMIC b(0 TO 1) AS STRING
        REDIM a(0 TO 199) AS LONG
        REDIM b(0 TO 9) AS STRING
        b(9) = STRING$(100, "b") + STR$(n)
        a(199) = n
        IF a(199) > 0 THEN ERROR 5
        REDIM a(0 TO 299) AS LONG
        REDIM b(0 TO 19) AS STRING
        PRINT a(0); b(0)
      END SUB
      """, afterJunk);
    // #1020: a cell is in memory only where an error can strike, so each of these strikes right behind a
    // write the optimizer could have kept back, or on one of two paths that left the cell different
    yield return Case("error behind a string emptied and filled again", junk + "\n" + """
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING, u AS STRING
        t = STRING$(200, "1") + STR$(n)
        u = t
        t = ""
        u = ""
        t = STRING$(200, "2") + STR$(n)
        u = STRING$(3000 + n, "3")
        IF n > 0 THEN ERROR 5
        PRINT t; u
      END SUB
      """, afterJunk);
    yield return Case("error on either side of an ERASE", junk + "\n" + """
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 199) AS LONG
        DIM DYNAMIC b(0 TO 9) AS STRING
        b(1) = STRING$(100, "b") + STR$(n)
        a(1) = n
        IF n MOD 3 = 0 THEN ERASE a
        IF n MOD 2 = 0 THEN ERASE b
        IF n MOD 5 = 0 THEN REDIM a(0 TO 299) AS LONG
        IF n > 0 THEN ERROR 5
        PRINT a(1); b(1)
      END SUB
      """, afterJunk);
    yield return Case("error in a division behind a write", junk + "\n" + """
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING, q AS LONG
        t = STRING$(200, "d") + STR$(n)
        q = 100 \ (n - n)
        t = ""
        PRINT q; t
      END SUB
      """, afterJunk);
    yield return Case("local string", """
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING
        t = STRING$(200, "x") + STR$(n)
        IF LEN(t) > 0 THEN ERROR 5
        PRINT t
      END SUB
      """);
    yield return Case("function result", """
      DECLARE FUNCTION Make$(BYVAL n AS LONG)
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING
        t = "old" + STR$(n)
        t = Make$(n)
        PRINT t
      END SUB
      FUNCTION Make$(BYVAL n AS LONG)
        Make$ = STRING$(200, "r") + STR$(n)
        IF n > 0 THEN ERROR 5
      END FUNCTION
      """);
    yield return Case("BYVAL string", """
      DECLARE SUB Take(BYVAL t AS STRING)
      SUB Work(BYVAL n AS LONG)
        CALL Take(STRING$(200, "v") + STR$(n))
      END SUB
      SUB Take(BYVAL t AS STRING)
        IF LEN(t) > 0 THEN ERROR 5
        PRINT t
      END SUB
      """);
    yield return Case("string arrays", """
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 3, 1 TO 2) AS STRING
        DIM b(1 TO 3) AS STRING
        DIM i AS LONG
        FOR i = 1 TO 3
          a(i, 2) = STRING$(60, "a") + STR$(n)
          b(i) = STRING$(60, "b") + STR$(i)
        NEXT i
        IF LEN(a(3, 2)) > LEN(b(1)) - 9 THEN ERROR 5
      END SUB
      """);
    yield return Case("erased array", """
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 255) AS DWORD
        DIM DYNAMIC b(0 TO 9) AS STRING
        b(3) = STRING$(200, "e") + STR$(n)
        a(0) = n
        ERASE b
        ERASE a
        ERROR 5
      END SUB
      """);
    yield return Case("two procedures at once", """
      DECLARE SUB Inner(t AS STRING)
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 99) AS LONG
        DIM t AS STRING
        t = STRING$(200, "o") + STR$(n)
        a(3) = n
        CALL Inner(t)
        PRINT t; a(3)
      END SUB
      SUB Inner(t AS STRING)
        DIM DYNAMIC a(0 TO 99) AS LONG
        DIM u AS STRING
        u = t + "u"
        t = u + "t"
        a(5) = LEN(u)
        ERROR 5
        PRINT u; a(5)
      END SUB
      """);
    yield return Case("recursion", """
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING
        t = STRING$(200, "r") + STR$(n)
        IF n < 0 THEN ERROR 5
        IF n > 0 THEN CALL Work(-6)
        CALL Work(n + 1)
        PRINT t
      END SUB
      """);
    yield return Case("raised by the runtime", """
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING, f AS LONG
        t = STRING$(200, "f") + STR$(n)
        f = FREEFILE
        OPEN "NOSUCH.FIL" FOR INPUT AS #f
        PRINT t
      END SUB
      """);
    yield return Case("handler in the procedure itself", """
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 99) AS LONG
        DIM t AS STRING
        t = STRING$(200, "h") + STR$(n)
        a(7) = n
        ON ERROR GOTO Own
        ERROR 5
        IF t <> STRING$(200, "h") + STR$(n) OR a(7) <> n THEN PRINT "lost"; n
        EXIT SUB
        Own:
        RESUME NEXT
      END SUB
      """, hits: 0);
    yield return Case("resumed inside the procedures", """
      DECLARE SUB Inner(BYVAL t AS STRING, BYVAL n AS LONG)
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 99) AS LONG
        DIM t AS STRING
        t = STRING$(200, "i") + STR$(n)
        a(7) = n
        CALL Inner(t + "x", n)
        IF t <> STRING$(200, "i") + STR$(n) OR a(7) <> n THEN PRINT "lost"; n
      END SUB
      SUB Inner(BYVAL t AS STRING, BYVAL n AS LONG)
        DIM DYNAMIC b(0 TO 9) AS STRING
        b(3) = t + "y"
        ERROR 5
        IF b(3) <> STRING$(200, "i") + STR$(n) + "xy" THEN PRINT "gone"; n
      END SUB
      """, resume: "RESUME NEXT");
    yield return Case("handler that resumes at a label", """
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING
        t = STRING$(200, "h") + STR$(n)
        CALL Nested(t)
        IF RIGHT$(t, 1) <> "n" THEN PRINT "lost"; n
      END SUB
      SUB Nested(t AS STRING)
        DIM u AS STRING
        u = t + "n"
        ON ERROR GOTO Own
        ERROR 5
        EXIT SUB
        Own:
        ON ERROR GOTO 0
        RESUME Leave
        Leave:
        t = u
      END SUB
      """, hits: 0);
    yield return Case("far code segment", """
      $SEGMENT
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 99) AS LONG
        DIM DYNAMIC b(0 TO 3) AS STRING
        DIM t AS STRING
        t = STRING$(200, "s") + STR$(n)
        b(2) = t + "b"
        a(3) = LEN(b(2))
        IF a(3) > 0 THEN ERROR 5
        PRINT t
      END SUB
      """);
    yield return Case("OPTIMIZE SPEED", """
      $OPTIMIZE SPEED
      SUB Work(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 99) AS LONG
        DIM DYNAMIC b(0 TO 3) AS STRING
        DIM t AS STRING
        t = STRING$(200, "s") + STR$(n)
        b(2) = t + "b"
        a(3) = LEN(b(2))
        IF a(3) > 0 THEN ERROR 5
        PRINT t
      END SUB
      """);
    yield return Case("EXIT FAR", """
      DECLARE SUB Leave(BYVAL n AS LONG)
      SUB Work(BYVAL n AS LONG)
        EXIT FAR AT Landed
        CALL Leave(n)
        PRINT "not here"
        Landed:
      END SUB
      SUB Leave(BYVAL n AS LONG)
        DIM DYNAMIC a(0 TO 99) AS LONG
        DIM t AS STRING
        t = STRING$(200, "l") + STR$(n)
        a(1) = LEN(t)
        IF a(1) > 0 THEN EXIT FAR
        PRINT t
      END SUB
      """, hits: 0);
  }

  [TestCaseSource(nameof(Cases))]
  public void Error_GivenProceduresItLeaves_ThenTheirStringsAndArraysAreReleased(string source, int hits) {
    foreach (var dialect in new[] { Dialect.Pb35, Dialect.Pb36 })
      foreach (var optimize in new[] { false, true }) {
        var cpu = Cpu8086.Run(IssueProgram.Build(source, dialect, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 600_000_000);
        Assert.That(fault, Is.Null, $"{dialect} optimize={optimize}: {fault?.Message}");
        Assert.That(cpu.Output.Replace("\r", ""), Is.EqualTo($"done {hits} keep 1held 2\n"), $"{dialect} optimize={optimize}");
      }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Error_GivenAStringALambdaCaptures_ThenItIsReleasedThroughTheRecord(bool optimize) {
    var source = Program(_CALL, """
      TYPE Op AS FUNCTION(BYVAL k AS LONG) AS LONG
      SUB Work(BYVAL n AS LONG)
        LOCAL t AS STRING, f AS Op
        t = STRING$(200, "c") + STR$(n)
        f = FUNCTION(BYVAL k AS LONG) AS LONG = LEN(t) + k
        IF f(n) > 0 THEN ERROR 5
        PRINT t
      END SUB
      """);
    var cpu = Cpu8086.Run(IssueProgram.Build(source, Dialect.Pb36, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 600_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(cpu.Output.Replace("\r", ""), Is.EqualTo($"done {_ROUNDS} keep 1held 2\n"));
  }

  [Test]
  public void Error_GivenNoHandlerArmed_ThenTheProgramStillEndsWithTheRuntimeError() {
    const string SOURCE = """
      DECLARE SUB Work(BYVAL n AS LONG)
      ON ERROR GOTO Trap
      ON ERROR GOTO 0
      CALL Work(1)
      PRINT "not here"
      END
      Trap:
      PRINT "nor here"
      RESUME NEXT
      SUB Work(BYVAL n AS LONG)
        DIM t AS STRING
        t = STR$(n)
        PRINT "in"; t
        ERROR 5
      END SUB
      """;
    foreach (var optimize in new[] { false, true }) {
      var cpu = Cpu8086.Run(IssueProgram.Build(SOURCE, Dialect.Pb35, optimize), new Dictionary<string, byte[]>(), out var fault);
      Assert.That(fault, Is.Null, fault?.Message);
      Assert.That(cpu.Output, Does.StartWith("in 1").And.Contain("RUNTIME ERROR").And.Not.Contain("here"));
    }
  }

  [Test]
  public void Lowering_GivenNoHandlerInTheProgram_ThenNoProcedureLinksARecord() {
    const string WORK = "SUB Work(BYVAL n AS LONG)\n DIM t AS STRING\n t = STR$(n)\n PRINT t\nEND SUB\n";
    static bool Needs(string source) => IrLowering.NeedsUnwindRecords(
      Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35));
    Assert.Multiple(() => {
      Assert.That(Needs("CALL Work(1)\nEND\n" + WORK), Is.False);
      Assert.That(Needs("ON ERROR GOTO 0\nCALL Work(1)\nEND\n" + WORK), Is.False);
      Assert.That(Needs("ON ERROR GOTO T\nCALL Work(1)\nEND\nT:\nRESUME NEXT\n" + WORK), Is.True);
    });
  }
}
