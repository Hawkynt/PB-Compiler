using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #996: <c>LINE INPUT #</c> and <c>INPUT #</c> read a line or a field whole, as genuine PBC 3.50
/// does; the DOS runtime split it at 255 bytes and the portable one dropped what was past 1024. Every
/// expected answer was read off PBC 3.50 under DOSBox-X. <c>{13}</c> stands for the byte with that code.
/// </summary>
[TestFixture]
public sealed class WholeLineInputTests {

  /// <summary>One file, and what reading it to its end as lines, as text fields and as numbers answers; null is not asked.</summary>
  private sealed record Sample(string Name, string Content, string? Lines, string? Fields, string? Numbers, bool LineFeedAlone = false);

  private const string _CRLF = "CHR$(13) + CHR$(10)";
  private const string _Q = "CHR$(34)";

  private static readonly Sample[] _SAMPLES = [
    new("2000 bytes", $"STRING$(2000, \"x\") + \",z\" + {_CRLF} + \"y\" + {_CRLF}", "[2002x][y]", "[2000x][z][y]", null),
    new("300 bytes", $"STRING$(300, \"a\") + {_CRLF} + \"y\" + {_CRLF}", "[300a][y]", "[300a][y]", null),
    new("254 bytes", $"STRING$(254, \"d\") + {_CRLF} + \"y\" + {_CRLF}", "[254d][y]", "[254d][y]", null),
    new("255 bytes", $"STRING$(255, \"b\") + {_CRLF} + \"y\" + {_CRLF}", "[255b][y]", "[255b][y]", null),
    new("256 bytes", $"STRING$(256, \"c\") + {_CRLF} + \"y\" + {_CRLF}", "[256c][y]", "[256c][y]", null),
    new("300 quoted bytes", $"{_Q} + STRING$(300, \"g\") + {_Q} + \",z\" + {_CRLF}", null, "[300g][z]", null),
    new("empty fields and lines", $"\",z\" + {_CRLF} + {_CRLF} + \"k\" + CHR$(9) + \",z\"", "[,z][][k{9},z]", "[][z][][k][z]", null),
    new("line feeds alone", "\"a\" + CHR$(10) + \"b,c\" + CHR$(10) + \"d\"", "[a{10}b,c{10}d]", "[ab][cd]", null, LineFeedAlone: true),
    new("a quote left open", $"{_Q} + \"open\" + {_CRLF} + \"next,z\" + {_CRLF}", "[{34}open][next,z]", "[open{13}{10}next,z{13}{10}]", null),
    new("quoted fields", $"{_Q} + {_Q} + \",\" + {_Q} + \"a,b\" + {_Q} + \",\" + CHR$(9) + \"t\" + {_CRLF}", "[{34}{34},{34}a,b{34},{9}t]", "[][a,b][t]", null),
    new("a quote inside", $"\"a\" + {_Q} + \"b\" + {_Q} + \",c\" + {_CRLF}", "[a{34}b{34},c]", "[a{34}b{34}][c]", null),
    new("blank lines", $"{_CRLF} + {_CRLF} + \"a\" + {_CRLF} + {_CRLF}", "[][][a][]", "[][][a][]", null),
    new("byte 26", $"\"a\" + CHR$(26) + \"b\" + {_CRLF} + \"c\" + {_CRLF}", "[a]", "[a]", null),
    new("carriage returns alone", "CHR$(13) + CHR$(13) + \"a\" + CHR$(13)", "[][][a]", "[][][a]", null),
    new("text after a quote", $"{_Q} + \" in \" + {_Q} + \" junk,z\" + {_CRLF}", null, "[ in ][junk][z]", null),
    new("trailing blanks", $"{_Q} + \"in\" + {_Q} + \"  \" + {_CRLF} + \"z , y\" + {_CRLF}", "[{34}in{34}  ][z , y]", "[in][z ][y]", null),
    new("numbers by blanks", $"\"1 2 3\" + {_CRLF} + \"4\" + {_CRLF}", null, "[1 2 3][4]", "[1][2][3][4]"),
    new("numbers and a blank line", $"\"1,2\" + {_CRLF} + {_CRLF} + \"3\" + {_CRLF}", null, "[1][2][][3]", "[1][2][0][3]"),
    new("numbers between blanks", $"\" 1  ,  2  \" + {_CRLF} + \"3\" + {_CRLF}", null, "[1  ][2  ][3]", "[1][2][3]"),
    new("a quoted number", $"{_Q} + \"5\" + {_Q} + \",6\" + {_CRLF}", null, "[5][6]", "[0][6]"),
    new("no number", $"\"7abc,abc,\" + {_CRLF} + \",9\" + {_CRLF}", null, null, "[7][0][0][0][9]"),
    new("a number over tabs", $"\"1\" + CHR$(9) + \"2\" + CHR$(9) + \"x,3\" + {_CRLF}", null, "[12x][3]", "[12][3]"),
  ];

  private const string _TAIL = """

    END
    SUB Show(s$)
      DIM i AS INTEGER, c AS INTEGER
      IF LEN(s$) > 250 THEN PRINT "["; LTRIM$(STR$(LEN(s$))); LEFT$(s$, 1); "]"; : EXIT SUB
      PRINT "[";
      FOR i = 1 TO LEN(s$)
        c = ASC(MID$(s$, i, 1))
        IF c < 32 OR c = 34 THEN PRINT "{"; LTRIM$(STR$(c)); "}"; ELSE PRINT CHR$(c);
      NEXT
      PRINT "]";
    END SUB
    """;

  private static string Program(string content, string read) => $"""
    DECLARE SUB Show(s$)
    DIM a AS STRING, n AS LONG
    OPEN "T.TXT" FOR BINARY AS #1
    PUT$ #1, {content}
    CLOSE #1
    OPEN "T.TXT" FOR INPUT AS #1
    WHILE NOT EOF(1)
      {read}
    WEND
    CLOSE #1
    KILL "T.TXT"
    """ + _TAIL;

  private static IEnumerable<(string Kind, string Read, string Expected, Sample Sample)> Reads()
    => from sample in _SAMPLES
       from kind in new[] {
         ("lines", "LINE INPUT #1, a\n  Show a", sample.Lines),
         ("fields", "INPUT #1, a\n  Show a", sample.Fields),
         ("numbers", "INPUT #1, n\n  PRINT \"[\"; LTRIM$(STR$(n)); \"]\";", sample.Numbers),
       }
       where kind.Item3 is not null
       select (kind.Item1, kind.Item2, kind.Item3!, sample);

  private static IEnumerable<TestCaseData> DosCases()
    => from read in Reads()
       from optimize in new[] { false, true }
       select new TestCaseData(Program(read.Sample.Content, read.Read), read.Expected, optimize)
         .SetName($"Dos_GivenAFile_ThenItReadsAsPbc350ReadsIt({read.Sample.Name}, {read.Kind}, {optimize})");

  [TestCaseSource(nameof(DosCases))]
  public void Dos_GivenAFile_ThenItReadsAsPbc350ReadsIt(string source, string expected, bool optimize)
    => Assert.That(RunDos(source, Dialect.Pb35, optimize).Output, Is.EqualTo(expected));

  // the flat targets end a printed line with an LF, so there an LF alone does end one
  private static IEnumerable<TestCaseData> FlatCases()
    => from read in Reads()
       where !read.Sample.LineFeedAlone
       from platform in new[] { "x86-32", "x64" }
       select new TestCaseData(Program(read.Sample.Content, read.Read), read.Expected, platform)
         .SetName($"Flat_GivenAFile_ThenItReadsAsPbc350ReadsIt({read.Sample.Name}, {read.Kind}, {platform})");

  [TestCaseSource(nameof(FlatCases))]
  public void Flat_GivenAFile_ThenItReadsAsPbc350ReadsIt(string source, string expected, string platform)
    => Assert.That(FlatTargets.Run(platform, source).TrimEnd('\n'), Is.EqualTo(expected));

  private const string _TOO_LONG = """
    DIM a AS STRING, i AS INTEGER
    OPEN "T.TXT" FOR BINARY AS #1
    FOR i = 1 TO 5
      PUT$ #1, STRING$(8000, "x")
    NEXT
    PUT$ #1, CHR$(13) + CHR$(10) + "y" + CHR$(13) + CHR$(10)
    CLOSE #1
    OPEN "T.TXT" FOR INPUT AS #1
    ON ERROR GOTO Trap
    a = "?"
    LINE INPUT #1, a
    PRINT LEN(a); LEFT$(a, 1)
    WHILE NOT EOF(1)
      LINE INPUT #1, a
      PRINT LEN(a); LEFT$(a, 1)
    WEND
    CLOSE #1
    KILL "T.TXT"
    END
    Trap:
    PRINT "err"; ERR;
    RESUME NEXT
    """;

  private const string _TOO_LONG_ANSWER = "err 15  1 ?\n 7360 x\n 1 y\n";

  [TestCase(false)]
  [TestCase(true)]
  public void Dos_GivenALineLongerThanAString_ThenError15LeavesTheRestToTheNextRead(bool optimize)
    => Assert.That(RunDos(_TOO_LONG, Dialect.Pb35, optimize).Output, Is.EqualTo(_TOO_LONG_ANSWER));

  [Test]
  public void Dos_GivenManyLongLines_ThenTheirStringsAreReleased()
    => Assert.That(RunDos("""
      DIM a AS STRING, i AS INTEGER
      OPEN "T.TXT" FOR OUTPUT AS #1
      FOR i = 1 TO 40
        PRINT #1, STRING$(5000, "x")
      NEXT
      CLOSE #1
      OPEN "T.TXT" FOR INPUT AS #1
      FOR i = 1 TO 40
        LINE INPUT #1, a
      NEXT
      PRINT i; LEN(a)
      """, Dialect.Pb35, true).Output, Is.EqualTo(" 41  5000 \n"));

  private static (string Output, Cpu8086 Cpu) RunDos(string source, Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(source, dialect, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 400_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    return (cpu.Output.Replace("\r\n", "\n"), cpu);
  }
}
