using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary><c>TAB(n)</c> on the screen and in a file; the expected text was read off PBC 3.50 (#1004).</summary>
[TestFixture]
public sealed class PrintTabTests {

  private static readonly (string Items, string Expected)[] _cases = [
    ("\"tab\"; TAB(2); \"z\"", "tab\n z"),
    ("\"abc\"; TAB(3); \"z\"", "abc\n  z"),
    ("\"abc\"; TAB(4); \"z\"", "abcz"),
    ("\"abc\"; TAB(6); \"z\"", "abc  z"),
    ("\"abc\"; TAB(1); \"z\"", "abc\nz"),
    ("\"abc\"; TAB(2); TAB(2); \"z\"", "abc\n z"),
    ("\"A\"; TAB(0); \"z\"", "A\nz"),
    ("TAB(0); \"B\"", "B"),
    ("TAB(1); \"C\"", "C"),
    ("\"D\"; TAB(-3); \"z\"", "D\nz"),
    ("TAB(-3); \"E\"", "E"),
    ("\"Ab\"; TAB(256); \"z\"", "Ab" + new string(' ', 253) + "z"),
    ("\"Ab\"; TAB(257); \"z\"", "Ab\nz"),
    ("\"Ab\"; TAB(32767); \"z\"", "Ab\nz"),
  ];

  private static string Expected => string.Concat(_cases.Select(entry => entry.Expected + "\n"));

  private static string Printed(string channel) => string.Concat(_cases.Select(entry => $"PRINT {channel}{entry.Items}\n"));

  private static string Lines(string text) => text.Replace("\r\n", "\n").TrimEnd('\n') + "\n";

  [TestCase("dos")]
  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Tab_GivenAColumn_ThenTheScreenMatchesPbc(string platform)
    => Assert.That(Lines(FlatTargets.Run(platform, Printed(""))), Is.EqualTo(Expected));

  [TestCase("dos")]
  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Tab_GivenAColumn_ThenTheFileMatchesPbc(string platform)
    => Assert.That(Lines(FlatTargets.Run(platform, "OPEN \"T.TXT\" FOR OUTPUT AS #1\n" + Printed("#1, ") + """
      CLOSE #1
      OPEN "T.TXT" FOR INPUT AS #1
      WHILE NOT EOF(1)
        LINE INPUT #1, a$
        PRINT a$
      WEND
      CLOSE #1
      """)), Is.EqualTo(Expected));

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, true)]
  public void Tab_GivenAColumnKnownAtRunTime_ThenFileBytesMatchPbc(Dialect dialect, bool optimize) {
    var files = new Dictionary<string, byte[]>();
    var cpu = Exec.Cpu8086.Run(IssueProgram.Build("""
      n% = VAL("2")
      PRINT "screen text";
      OPEN "T.TXT" FOR OUTPUT AS #1
      PRINT #1, "tab"; TAB(n%); "z"
      CLOSE #1
      PRINT TAB(13); "s"
      END
      """, dialect, optimize), files, out var fault);
    Assert.Multiple(() => {
      Assert.That(fault, Is.Null);
      Assert.That(cpu.Output.Trim(), Is.EqualTo("screen text s"));
      Assert.That(cpu.FileBytes("T.TXT"), Is.EqualTo("tab\r\n z\r\n"u8.ToArray()));
    });
  }
}
