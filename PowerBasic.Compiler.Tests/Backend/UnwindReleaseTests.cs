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
/// Every case runs more rounds than the 64 KiB heaps could hold if one round leaked, and checks a
/// string and an array of the module that a release of the wrong cell would damage.
/// </summary>
[TestFixture]
public sealed class UnwindReleaseTests {

  private const int _ROUNDS = 600;

  private static string Program(string call, string procedures) => $"""
    DECLARE SUB Work(BYVAL n AS LONG)
    DIM k AS LONG, hits AS LONG, keep AS STRING
    DIM DYNAMIC held(0 TO 9) AS STRING
    keep = "keep" + STR$(1)
    held(9) = "held" + STR$(2)
    ON ERROR GOTO Trap
    FOR k = 1 TO {_ROUNDS}
      {call}
    NEXT k
    PRINT "done"; hits; keep; held(9)
    END
    Trap:
    hits = hits + 1
    RESUME NEXT

    {procedures}
    """;

  private const string _CALL = "CALL Work(k)";

  private static IEnumerable<TestCaseData> Cases() {
    TestCaseData Case(string name, string procedures, string call = _CALL, int hits = _ROUNDS)
      => new TestCaseData(Program(call, procedures), hits).SetArgDisplayNames(name);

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

  /// <summary>
  /// A procedure pays for its record with a link, an unlink and data: what releases a string or an array is
  /// shared, so a second procedure like the first adds little more than without a handler (#1009).
  /// </summary>
  [TestCase("DIM t AS STRING\n t = STR$(n)\n PRINT t", 44)]
  [TestCase("DIM DYNAMIC a(0 TO 9) AS LONG\n a(1) = n\n PRINT a(1)", 80)]
  [TestCase("DIM t AS STRING\n DIM DYNAMIC a(0 TO 9) AS LONG\n DIM DYNAMIC b(0 TO 9) AS LONG\n t = STR$(n)\n a(1) = n\n b(1) = n\n PRINT t; a(1); b(1)", 160)]
  public void Build_GivenAnotherProcedureThatOwnsTheSameKinds_ThenItsRecordCostsNoReleasingCode(string body, int allowance) {
    int Size(string handler, int procedures) {
      var source = handler + string.Concat(Enumerable.Range(1, procedures).Select(i => $"CALL Work{i}({i})\n")) + "END\nTrap:\nEND\n"
        + string.Concat(Enumerable.Range(1, procedures).Select(i => $"SUB Work{i}(BYVAL n AS LONG)\n {body}\n PRINT {i}\nEND SUB\n"));
      return IssueProgram.Build(source, Dialect.Pb36, optimize: false).Length;
    }

    var plain = Size("", 9) - Size("", 1);
    var unwinding = Size("ON ERROR GOTO Trap\n", 9) - Size("ON ERROR GOTO Trap\n", 1);
    TestContext.Out.WriteLine($"{(unwinding - plain) / 8} bytes a procedure");
    Assert.That((unwinding - plain) / 8, Is.LessThanOrEqualTo(allowance));
  }
}
