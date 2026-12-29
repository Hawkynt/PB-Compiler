namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>A procedure's variables start at zero on every call, wherever the optimizer puts the call (#1033, #1034).</summary>
[TestFixture]
public sealed class VariableZeroStartTests {

  /// <summary>An array, a record and a string of procedures small enough to be inlined into the loop that calls them.</summary>
  private const string _calledInALoop = """
    DIM i AS INTEGER, t AS LONG
    FOR i = 1 TO 200
     t = t + Work(i)
    NEXT
    PRINT t
    FOR i = 1 TO 200
     t = t + Rec(i) + Txt(i)
    NEXT
    PRINT t
    FUNCTION Work(BYVAL n AS INTEGER) AS LONG
     DIM q(0 TO 15) AS LONG
     q(n AND 15) = q(n AND 15) + 1
     q((n \ 3) AND 15) = q((n \ 3) AND 15) + 2
     Work = q(n AND 7) + q(3)
    END FUNCTION
    TYPE R
     a AS LONG
     b AS INTEGER
    END TYPE
    FUNCTION Rec(BYVAL n AS INTEGER) AS LONG
     DIM r AS R
     IF n AND 1 THEN r.a = r.a + n
     r.b = r.b + 1
     Rec = r.a + r.b
    END FUNCTION
    FUNCTION Txt(BYVAL n AS INTEGER) AS LONG
     DIM s AS STRING, c AS LONG
     IF n AND 2 THEN s = s + "ab": c = c + 1
     s = s + "c"
     Txt = LEN(s) + c
    END FUNCTION
    """;

  /// <summary>Local arrays with a computed index, some of them split into their elements.</summary>
  private const string _splitArrays = """
    DIM i AS INTEGER, t AS LONG
    FOR i = 1 TO 5
     Work i
    NEXT
    FOR i = 1 TO 3
     Small i
    NEXT
    SUB Work(BYVAL n AS INTEGER)
     DIM q(0 TO 7) AS LONG, k AS INTEGER
     FOR k = 0 TO n : q((k * n) AND 7) = q((k * n) AND 7) + k + 1 : NEXT
     PRINT q(0); q(1); q(2); q(3); q(4); q(5); q(6); q(7)
    END SUB
    SUB Small(BYVAL n AS INTEGER)
     DIM q(1 TO 3) AS LONG
     q(n) = q(n) + n
     PRINT q(1); q(2); q(3)
    END SUB
    """;

  /// <summary>A tail call that becomes a jump.</summary>
  private const string _tailCall = """
    DIM t AS LONG
    PRINT Walk(9, 0)
    FUNCTION Walk(BYVAL n AS LONG, BYVAL acc AS LONG) AS LONG
     DIM q(0 TO 7) AS LONG
     q(n AND 7) = q(n AND 7) + n
     q((n \ 2) AND 7) = q((n \ 2) AND 7) + 1
     IF n = 0 THEN Walk = acc: EXIT FUNCTION
     Walk = Walk(n - 1, acc * 2 + q(n AND 3) + q(4))
    END FUNCTION
    """;

  /// <summary>A local array of strings: what a pass put into it is gone on the next one.</summary>
  private const string _strings = """
    DIM i AS INTEGER, t AS LONG
    FOR i = 1 TO 9
      t = t * 2 + Words(i)
    NEXT
    PRINT t
    FUNCTION Words(BYVAL n AS INTEGER) AS LONG
      DIM w(0 TO 3) AS STRING
      w(n AND 3) = w(n AND 3) + "ab"
      Words = LEN(w(0)) + LEN(w(1)) * 3
    END FUNCTION
    """;

  /// <summary>A comparison as a value, and variables on a stack another procedure has used.</summary>
  private const string _dirtyStack = """
    TYPE R
     a AS LONG
     b AS LONG
    END TYPE
    DIM i AS INTEGER, j AS DWORD
    i = VAL("0")
    j = i
    PRINT j = 0; i = 0; (j = 0)
    Dirty
    Look
    SUB Dirty
     DIM z(1 TO 40) AS LONG, k AS INTEGER
     FOR k = 1 TO 40 : z(k) = k * 77777 : NEXT
     PRINT z(VAL("3"))
    END SUB
    SUB Look
     DIM r AS R, s AS STRING * 6, q(1 TO 4) AS LONG
     PRINT r.a; r.b; ASC(s); q(VAL("2"))
     r.a = 5
    END SUB
    """;

  private static readonly Dictionary<string, (string Source, string Expected)> _programs = new() {
    ["called in a loop"] = (_calledInALoop, "172 10872"),
    ["split arrays"] = (_splitArrays, "1 2 0 0 0 0 0 0 1 0 2 0 3 0 0 0 1 4 0 2 0 0 3 0 9 0 0 0 6 0 0 0 1 6 3 0 5 2 0 4 1 0 0 0 2 0 0 0 3"),
    ["tail call"] = (_tailCall, "3825"),
    ["strings"] = (_strings, "1706"),
    ["dirty stack"] = (_dirtyStack, "-1 -1 -1 233331 0 0 0 0"),
  };

  private static IEnumerable<string> Programs => _programs.Keys;

  [Test, Combinatorial]
  public void Run_GivenARepeatedCall_ThenItFindsItsVariablesAtZero(
      [ValueSource(nameof(Programs))] string program, [ValueSource(typeof(FlatTargets), nameof(FlatTargets.Platforms))] string platform)
    => Assert.That(Numbers(FlatTargets.Run(platform, _programs[program].Source)), Is.EqualTo(_programs[program].Expected));

  /// <summary>DOS without an external emulator.</summary>
  [Test, Combinatorial]
  public void Run_GivenARepeatedCallOnDos_ThenItFindsItsVariablesAtZero(
      [ValueSource(nameof(Programs))] string program, [Values] bool optimize)
    => Assert.That(Numbers(ProcedureValueTests.RunInProcess(_programs[program].Source, optimize)), Is.EqualTo(_programs[program].Expected));

  [Test, Combinatorial]
  public void Run_GivenARepeatedCallOnAHost_ThenItFindsItsVariablesAtZero(
      [ValueSource(nameof(Programs))] string program, [ValueSource(typeof(HostedTargets), nameof(HostedTargets.Emitters))] string emitter, [Values] bool optimize)
    => Assert.That(Numbers(HostedTargets.Run(emitter, _programs[program].Source, optimize)), Is.EqualTo(_programs[program].Expected));

  private static string Numbers(string output)
    => string.Join(' ', output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
}
