using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The strings MKQ$, MKF$ and MKB$ write, what CVQ, CVF and CVB read back (#1017), and the error 5 of
/// every CVx whose string ends before its last byte (#1016). The expected lines were read off PBC 3.50.
/// </summary>
[TestFixture]
public sealed class BinaryRecordTests {

  private static readonly string[] _platforms = ["dos", "x86-32", "x64", "6502"];

  private const string _short = """
    ON ERROR GOTO h
    s$ = "abcd"
    PRINT "cvi"; CVI("a")
    PRINT "empty"; CVI("")
    PRINT "cvbyt"; CVBYT("")
    PRINT "cvl"; CVL("abc")
    PRINT "cvs"; CVS("abc")
    PRINT "cvd"; CVD("abc")
    PRINT "cve"; CVE("abcdefgh")
    PRINT "cvwrd"; CVWRD("a")
    PRINT "cvdwd"; CVDWD("abc")
    PRINT "cvq"; CVQ("abc")
    PRINT "cvf"; CVF("abc")
    PRINT "cvb"; CVB("abcdefgh")
    PRINT "at 3"; CVI(s$, 3)
    PRINT "at 4"; CVI(s$, 4)
    PRINT "at 5"; CVI(s$, 5)
    PRINT "byte 5"; CVBYT(s$, 5)
    PRINT "long 2"; CVL(s$, 2)
    PRINT "at 1"; CVI(s$, 1)
    END
    h:
    PRINT "err"; ERR
    RESUME NEXT
    """;

  [Test]
  public void Decode_GivenTooFewBytes_ThenErrorFive([ValueSource(nameof(_platforms))] string platform) {
    var text = string.Join('\n', Lines(FlatTargets.Run(platform, _short)));
    // whether the label in front of the failing call is already printed is not PBC's to decide here
    var errors = text.Split("err 5").Length - 1;
    Assert.Multiple(() => {
      Assert.That(errors, Is.EqualTo(16), text);
      Assert.That(text, Does.Contain("at 3 25699"));
      Assert.That(text, Does.Contain("at 1 25185"));
    });
  }

  private const string _images = """
    DECLARE SUB Show(s$)
    f@ = 1 : Show MKF$(f@) : PRINT CVF(MKF$(f@))
    f@ = -1 : Show MKF$(f@) : PRINT CVF(MKF$(f@))
    f@ = -12.5 : Show MKF$(f@) : PRINT CVF(MKF$(f@))
    f@ = 123456789012 : Show MKF$(f@) : PRINT CVF(MKF$(f@))
    b@@ = 0 : Show MKB$(b@@) : PRINT CVB(MKB$(b@@))
    b@@ = 1 : Show MKB$(b@@) : PRINT CVB(MKB$(b@@))
    b@@ = -1 : Show MKB$(b@@) : PRINT CVB(MKB$(b@@))
    b@@ = -12.5 : Show MKB$(b@@) : PRINT CVB(MKB$(b@@))
    PRINT CVB(CHR$(125) + STRING$(7, 0) + CHR$(17) + CHR$(0))
    q&& = 1234567890123
    PRINT CVQ(MKQ$(q&&)); CVQ("x" + MKQ$(q&&), 2); CVQ(MKQ$(2.5)); CVQ(MKQ$(3.5))
    PRINT CVF("x" + MKF$(12.25), 2); CVE("x" + MKE$(12.25), 2); CVB("x" + MKB$(12.25), 2)
    END
    SUB Show(s$)
      FOR i% = 1 TO LEN(s$) : PRINT HEX$(ASC(MID$(s$, i%, 1))); " "; : NEXT
    END SUB
    """;

  private const string _imagesExpected = """
    64 0 0 0 0 0 0 0  1
    9C FF FF FF FF FF FF FF -1
    1E FB FF FF FF FF FF FF -12.5
    D0 2F CE 73 3A B 0 0  123456789012
    0 0 0 0 0 0 0 0 0 0  0
    0 0 8A 5D 78 45 63 1 0 0  1
    0 0 76 A2 87 BA 9C FE 0 0 -1
    0 80 13 8B 29 E9 43 FE 1 0 -12.5
     125
     1234567890123  1234567890123  2  4
     12.25  12.25  12.25
    """;

  [Test]
  public void Encode_GivenQuadFixAndBcd_ThenTheBytesArePbcs([ValueSource(nameof(_platforms))] string platform)
    => Assert.That(Lines(FlatTargets.Run(platform, _images)), Is.EqualTo(Lines(_imagesExpected)));

  /// <summary>All 18 digits: more than the 53 bits of the in-process emulator's x87.</summary>
  [Test]
  public void Encode_GivenEighteenDigits_ThenTheLastOneIsRounded([ValueSource(nameof(_platforms))] string platform) {
    if (platform == "dos")
      FpuAssume.RequireExtendedPrecision();
    Assert.That(Lines(FlatTargets.Run(platform, """
      b@@ = 123456789012345678&& : GOSUB image
      b@@ = 2##/3 : GOSUB image
      END
      image:
      s$ = MKB$(b@@)
      FOR i% = 1 TO 10 : PRINT HEX$(ASC(MID$(s$, i%, 1))); " "; : NEXT
      PRINT CVB(s$)
      RETURN
      """)), Is.EqualTo(new[] {
      "4E F3 30 A6 4B 9B B6 1 11 0  1.23456789012346E+17",
      "AB AA 42 1A CD 79 40 9 FF FF  .666666666666667" }));
  }

  /// <summary>The DOS target on the emulator in this process, where the "dos" cases above need DOSBox.</summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Records_GivenTheDosTarget_ThenTheyMatchPbc(Dialect dialect, bool optimize) {
    Assert.That(Lines(Dos(_images, dialect, optimize)), Is.EqualTo(Lines(_imagesExpected)));
    Assert.That(Dos(_short, dialect, optimize).Split("err 5").Length - 1, Is.EqualTo(16));
  }

  private static string Dos(string source, Dialect dialect, bool optimize) {
    var cpu = Exec.Cpu8086.Run(IssueProgram.Build(source + "\n", dialect, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 40_000_000);
    Assert.That(fault, Is.Null);
    return cpu.Output;
  }

  [TestCase(Dialect.Pb30)]
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Bind_GivenAPowerBasicDialect_ThenTheConversionsAreThere(Dialect dialect)
    => Assert.That(Errors("a$ = MKQ$(1) + MKF$(1) + MKB$(1)\nPRINT CVQ(a$); CVF(a$); CVB(a$)\n", dialect), Is.Empty);

  [Test]
  public void Bind_GivenAStartBefore35_ThenItIsRefused()
    => Assert.That(Errors("PRINT CVQ(\"abcdefghi\", 2)\n", Dialect.Pb30), Is.Not.Empty);

  [Test]
  public void Bind_GivenQuickBasic_ThenTheNamesAreTheProgramsOwn()
    => Assert.That(Errors("DECLARE FUNCTION CVB%(x%)\nPRINT CVB%(2)\nEND\nFUNCTION CVB%(x%)\nCVB% = x%\nEND FUNCTION\n", Dialect.Qb45), Is.Empty);

  private static IReadOnlyList<string> Errors(string source, Dialect dialect)
    => [.. Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect).Errors.Select(e => e.ToString())];

  private static string[] Lines(string text)
    => [.. text.ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0)];
}
