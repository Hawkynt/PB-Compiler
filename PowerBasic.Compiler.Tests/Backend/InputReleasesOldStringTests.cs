using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #920: <c>LINE INPUT #n, s</c> into a string that already holds a value must release that value,
/// as an assignment does. Reading a file line by line into one variable otherwise leaks a line per
/// read and dies with OUT OF STRING SPACE long before the end.
/// </summary>
[TestFixture]
public sealed class InputReleasesOldStringTests {

  // 1000 lines of 100 bytes: several times the string space a leak of every line could live with
  private const int _LINES = 1000;

  private static readonly string _FILE = string.Concat(Enumerable.Repeat(new string('x', 100) + "\r\n", _LINES));

  private static string Source(string read) => $$"""
    DIM t AS STRING
    DIM i AS LONG
    ON ERROR GOTO Trap
    OPEN "IN.TXT" FOR INPUT AS #1
    FOR i = 1 TO {{_LINES}}
      {{read}}
    NEXT i
    CLOSE #1
    PRINT "ok"; LEN(t)
    END
    Trap:
    PRINT "error"; ERR; "at"; i
    END
    """;

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void LineInput_GivenAStringThatHoldsAValue_ThenTheOldValueIsReleased(Dialect dialect, bool optimize)
    => AssertReadsToTheEnd(Source("LINE INPUT #1, t"), dialect, optimize, "ok 100 \n");

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Input_GivenAStringThatHoldsAValue_ThenTheOldValueIsReleased(Dialect dialect, bool optimize)
    => AssertReadsToTheEnd(Source("INPUT #1, t"), dialect, optimize, "ok 100 \n");

  private static void AssertReadsToTheEnd(string source, Dialect dialect, bool optimize, string expected) {
    var image = IssueProgram.Build(source, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]> { ["IN.TXT"] = System.Text.Encoding.ASCII.GetBytes(_FILE) },
      out var fault, maxSteps: 200_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    Assert.That(cpu.Output.Replace("\r", ""), Is.EqualTo(expected));
    var (output, _) = DosBoxRunner.RunWithFiles(image, [], extraFiles: new Dictionary<string, string> { ["IN.TXT"] = _FILE });
    Assert.That(DosBoxRunner.Normalize(output), Is.EqualTo(DosBoxRunner.Normalize(expected)));
  }
}
