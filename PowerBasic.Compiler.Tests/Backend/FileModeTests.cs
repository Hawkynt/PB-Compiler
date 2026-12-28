using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// What a file's mode decides: the statements it takes, where SEEK, GET and PUT count from, what LOC, SEEK
/// and EOF answer, and how RANDOM records follow each other. Every expected line was read off PBC 3.50
/// (#1005); each line is the statement's name, ERR and the values behind it.
/// </summary>
[TestFixture]
public sealed class FileModeTests {

  private static readonly string[] _platforms = ["dos", "x86-32", "x64", "6502"];

  private const string _binary = """
    DEFINT A-Z
    ON ERROR RESUME NEXT
    OPEN "B.DAT" FOR BINARY AS #1
    PUT$ #1, "0123456789"
    PRINT "put$"; ERR; LOC(1); SEEK(1); LOF(1); EOF(1)
    ERR = 0 : SEEK #1, -5 : PRINT "seek-5"; ERR; SEEK(1)
    ERR = 0 : SEEK #1, 30 : PRINT "seek30"; ERR; SEEK(1); LOF(1); EOF(1)
    ERR = 0 : GET #1, 0, i : PRINT "get0"; ERR; i; LOC(1); EOF(1)
    ERR = 0 : GET #1, 1, i : PRINT "get1"; ERR; i; LOC(1); EOF(1)
    ERR = 0 : GET #1, -1, i : PRINT "get-1"; ERR; i; LOC(1); EOF(1)
    ERR = 0 : GET #1, 8, i : PRINT "get8"; ERR; i; LOC(1); EOF(1)
    ERR = 0 : GET #1, 9, i : PRINT "get9"; ERR; i; LOC(1); EOF(1)
    ERR = 0 : GET #1, , i : PRINT "get,,"; ERR; i; LOC(1); EOF(1)
    ERR = 0 : SEEK #1, 0 : PRINT "seek0"; ERR; LOC(1); EOF(1)
    ERR = 0 : GET$ #1, 10, a$ : PRINT "get$10"; ERR; "["; a$; "]"; EOF(1)
    ERR = 0 : GET$ #1, 1, a$ : PRINT "get$1"; ERR; LEN(a$); LOC(1); EOF(1)
    ERR = 0 : PUT$ #1, "z" : PRINT "put$"; ERR; LOC(1); EOF(1)
    CLOSE #1
    """;

  private const string _binaryExpected = """
    put$ 0  10  10  10  0
    seek-5 63  10
    seek30 0  30  10  0
    get0 0  12592  2  0
    get1 0  12849  3  0
    get-1 63  12849  3  0
    get8 0  14648  10  0
    get9 0  57  10 -1
    get,, 0  0  10 -1
    seek0 0  0  0
    get$10 0 [0123456789] 0
    get$1 0  0  10 -1
    put$ 0  11  0
    """;

  private const string _random = """
    DEFINT A-Z
    ON ERROR RESUME NEXT
    OPEN "R.DAT" FOR RANDOM AS #1 LEN = 12
    PRINT "open"; ERR; LOC(1); SEEK(1); LOF(1); EOF(1)
    k& = 1
    PUT #1, , k& : PRINT "put,,"; ERR; LOC(1); SEEK(1); EOF(1)
    PUT #1, , k& : PRINT "put,,"; ERR; LOC(1); SEEK(1); EOF(1)
    PUT #1, 5, k& : PRINT "put5"; ERR; LOC(1); SEEK(1); EOF(1)
    GET #1, 1, k& : PRINT "get1"; ERR; LOC(1); SEEK(1); EOF(1)
    GET #1, , k& : PRINT "get,,"; ERR; k&; LOC(1); SEEK(1); EOF(1)
    GET #1, 6, k& : PRINT "get6"; ERR; k&; LOC(1); EOF(1)
    ERR = 0 : SEEK #1, 2 : PRINT "seek2"; ERR; LOC(1); SEEK(1); EOF(1)
    ERR = 0 : SEEK #1, 0 : PRINT "seek0"; ERR; LOC(1); SEEK(1)
    ERR = 0 : GET #1, 0, k& : PRINT "get0"; ERR
    b$ = "0123456789ABC"
    ERR = 0 : PUT #1, 2, b$ : PRINT "big put"; ERR
    ERR = 0 : GET #1, 2, b$ : PRINT "big get"; ERR
    ERR = 0 : GET$ #1, 2, b$ : PRINT "get$"; ERR; LEN(b$)
    ERR = 0 : PUT$ #1, "q" : PRINT "put$"; ERR
    CLOSE #1
    """;

  private const string _randomExpected = """
    open 0  0  1  0  0
    put,, 0  1  2  0
    put,, 0  2  3  0
    put5 0  5  6  0
    get1 0  1  2  0
    get,, 0  1  2  3  0
    get6 0  0  6 -1
    seek2 0  1  2  0
    seek0 63  1  2
    get0 63
    big put 59
    big get 59
    get$ 54  13
    put$ 54
    """;

  private const string _textModes = """
    DEFINT A-Z
    ON ERROR RESUME NEXT
    OPEN "S.TXT" FOR OUTPUT AS #1
    PRINT #1, "hello" + CHR$(26) + "end";
    ERR = 0 : x = EOF(1) : PRINT "eof out"; ERR
    ERR = 0 : a$ = INPUT$(1, #1) : PRINT "input$ out"; ERR
    ERR = 0 : LINE INPUT #1, a$ : PRINT "line input out"; ERR
    ERR = 0 : GET #1, , i : PRINT "get out"; ERR
    ERR = 0 : PUT$ #1, "z" : PRINT "put$ out"; ERR
    CLOSE #1
    ERR = 0 : OPEN "S.TXT" FOR INPUT AS #1
    a$ = INPUT$(2, #1) : PRINT "input$2"; ERR; a$; EOF(1)
    ERR = 0 : a$ = INPUT$(-1, #1) : PRINT "input$-1"; ERR
    ERR = 0 : a$ = INPUT$(0, #1) : PRINT "input$0"; ERR; LEN(a$)
    ERR = 0 : a$ = INPUT$(3, #1) : PRINT "input$3"; ERR; a$; EOF(1)
    ERR = 0 : a$ = INPUT$(1, #1) : PRINT "input$1"; ERR
    ERR = 0 : PRINT #1, "x" : PRINT "print in"; ERR
    ERR = 0 : PUT #1, , i : PRINT "put in"; ERR
    CLOSE #1
    ERR = 0 : x = EOF(1) : PRINT "eof closed"; ERR
    ERR = 0 : k = LOC(1) : PRINT "loc closed"; ERR
    ERR = 0 : SEEK #1, -1 : PRINT "seek closed"; ERR
    """;

  private const string _textModesExpected = """
    eof out 54
    input$ out 54
    line input out 54
    get out 54
    put$ out 54
    input$2 0 he 0
    input$-1 5
    input$0 0  0
    input$3 0 llo-1
    input$1 62
    print in 54
    put in 54
    eof closed 52
    loc closed 52
    seek closed 52
    """;

  private const string _textAt = """
    DEFINT A-Z
    ON ERROR RESUME NEXT
    OPEN "S.TXT" FOR OUTPUT AS #1
    PRINT #1, "hello" + CHR$(26) + "end";
    PRINT "out"; ERR; LOC(1); SEEK(1); LOF(1)
    CLOSE #1
    OPEN "S.TXT" FOR INPUT AS #1
    a$ = INPUT$(2, #1) : PRINT "input$2"; ERR; a$; LOC(1); SEEK(1); EOF(1)
    a$ = INPUT$(4, #1) : PRINT "input$4"; ERR; SEEK(1)
    ERR = 0 : a$ = INPUT$(50, #1) : PRINT "input$50"; ERR; SEEK(1)
    ERR = 0 : a$ = INPUT$(3, #1) : PRINT "input$3"; ERR; SEEK(1); EOF(1)
    ERR = 0 : SEEK #1, 1 : PRINT "seek1"; ERR; SEEK(1); EOF(1)
    ERR = 0 : SEEK #1, -5 : PRINT "seek-5"; ERR; SEEK(1)
    CLOSE #1
    OPEN "S.TXT" FOR OUTPUT AS #1
    ERR = 0 : PRINT #1, STRING$(130, "a"); : PRINT "out130"; ERR; LOC(1); SEEK(1); LOF(1)
    CLOSE #1
    OPEN "S.TXT" FOR INPUT AS #1
    a$ = INPUT$(129, #1) : PRINT "input$129"; ERR; LOC(1); SEEK(1); EOF(1)
    CLOSE #1
    """;

  private const string _textAtExpected = """
    out 0  0  9  9
    input$2 0 he 0  2  0
    input$4 62  2
    input$50 62  2
    input$3 0  5 -1
    seek1 0  1  0
    seek-5 63  1
    out130 0  1  130  130
    input$129 0  1  129  0
    """;

  // PBC 3.50 answers 54 or 208 to the LINE INPUT and the INPUT here, depending on what ran before them
  private const string _binaryText = """
    DEFINT A-Z
    ON ERROR RESUME NEXT
    OPEN "B.DAT" FOR BINARY AS #1
    PUT$ #1, "0123" : SEEK #1, 0 : a$ = "old"
    ERR = 0 : a$ = INPUT$(3, #1) : PRINT "input$"; ERR; a$; SEEK(1)
    ERR = 0 : LINE INPUT #1, a$ : PRINT "line input"; ERR; a$; SEEK(1)
    ERR = 0 : INPUT #1, a$ : PRINT "input"; ERR; a$; SEEK(1)
    ERR = 0 : PRINT #1, "x"; : PRINT "print"; ERR; LOF(1)
    CLOSE #1
    """;

  private const string _binaryTextExpected = """
    input$ 54 old 0
    line input 54 old 0
    input 54 old 0
    print 54  4
    """;

  private const string _fields = """
    DEFINT A-Z
    ON ERROR RESUME NEXT
    OPEN "R.DAT" FOR RANDOM AS #1 LEN = 12
    FIELD #1, 4 AS a$, 8 AS b$ : PRINT "field"; ERR; LEN(a$); LEN(b$)
    ERR = 0 : FIELD #1, 4 AS c$, 6 AS d$, 5 AS f$ : PRINT "over"; ERR; LEN(c$); LEN(d$); LEN(f$)
    LSET a$ = "ab" : LSET b$ = "xyz" : PUT #1, 1
    LSET a$ = "" : LSET b$ = "" : GET #1, 1
    PRINT "get["; a$; "]["; b$; "]["; c$; "]["; d$; "]"; LOC(1)
    CLOSE #1
    ERR = 0 : FIELD #1, 4 AS a$ : PRINT "closed"; ERR
    """;

  private const string _fieldsExpected = """
    field 0  4  8
    over 50  4  6  0
    get[ab  ][xyz     ][ab  ][xyz   ] 1
    closed 52
    """;

  private static IEnumerable<TestCaseData> Cases() {
    foreach (var platform in _platforms)
      foreach (var (name, source, expected) in ((string, string, string)[])[
        ("binary", _binary, _binaryExpected), ("random", _random, _randomExpected), ("textModes", _textModes, _textModesExpected),
        ("textPositions", _textAt, _textAtExpected), ("binaryText", _binaryText, _binaryTextExpected), ("fields", _fields, _fieldsExpected)])
        if (platform != "6502" || name != "textPositions")   // the C64's sequential files cannot seek
          yield return new TestCaseData(platform, source, expected).SetName($"File_GivenItsMode_ThenItMatchesPbc({platform},{name})");
  }

  /// <summary>Lines without the blank PRINT leaves behind a number.</summary>
  private static string[] Lines(string text) => [.. text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Select(line => line.TrimEnd())];

  [TestCaseSource(nameof(Cases))]
  public void File_GivenItsMode_ThenItMatchesPbc(string platform, string source, string expected)
    => Assert.That(Lines(FlatTargets.Run(platform, source)), Is.EqualTo(Lines(expected)));

  [TestCase("dos")]
  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Mke_GivenAnExtendedValue_ThenTheStringHoldsAllTenBytes(string platform)
    => Assert.That(Lines(FlatTargets.Run(platform, """
      DIM e AS EXT
      e = 1
      a$ = MKE$(e)
      PRINT LEN(a$); ASC(a$, 8); ASC(a$, 9); ASC(a$, 10); CVE(a$)
      """)), Is.EqualTo(new[] { " 10  128  255  63  1" }));

  /// <summary><c>ERR = n</c> sets the error code, its low byte, and no variable of that name.</summary>
  [TestCase("dos")]
  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Err_GivenAnAssignment_ThenErrAnswersItsLowByte(string platform)
    => Assert.That(Lines(FlatTargets.Run(platform, """
      ERR = 7 : PRINT ERR
      ERR = 300 : PRINT ERR
      ERR = -1 : PRINT ERR
      ERR = 0 : PRINT ERR
      """)), Is.EqualTo(new[] { " 7", " 44", " 255", " 0" }));

  /// <summary>The DOS target on the emulator in this process, where the "dos" cases above need DOSBox.</summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void File_GivenTheDosTarget_ThenItMatchesPbc(Dialect dialect, bool optimize) {
    foreach (var (source, expected) in ((string, string)[])[(_binary, _binaryExpected), (_random, _randomExpected), (_textModes, _textModesExpected), (_textAt, _textAtExpected), (_fields, _fieldsExpected)]) {
      var cpu = Exec.Cpu8086.Run(IssueProgram.Build(source + "\nEND\n", dialect, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 20_000_000);
      Assert.That(fault, Is.Null);
      Assert.That(Lines(cpu.Output), Is.EqualTo(Lines(expected)));
    }
  }
}
