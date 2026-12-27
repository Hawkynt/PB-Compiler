using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #958: <c>CBYT(300)</c> printed 300. CBYT is typed WORD, and the conversion went straight to
/// WORD, so the BYTE narrowing never happened. Its value is now narrowed like an assignment to a BYTE:
/// an out-of-range argument wraps, as <c>CWRD(-1)</c> already did, and the result stays in 0..255.
/// </summary>
[TestFixture]
public sealed class CbytNarrowingTests {

  private const string _PROGRAM = """
    PRINT CBYT(300)
    x% = 300
    PRINT CBYT(x%); CBYT(-1); CBYT(255.4); CBYT(300.7); CBYT(100) + CBYT(200)
    PRINT CWRD(-1)
    """;

  private const string _EXPECTED = " 44 \n 44  255  255  45  300 \n 65535 \n";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Run_GivenAnOutOfRangeCbyt_ThenTheResultIsAByte(Dialect dialect, bool optimize) {
    var image = IssueProgram.Build(_PROGRAM, dialect, optimize);
    Assert.That(Cpu8086.Run(image).Output.Replace("\r", ""), Is.EqualTo(_EXPECTED));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)), Is.EqualTo(DosBoxRunner.Normalize(_EXPECTED)));
  }

  [TestCase("x64")]
  [TestCase("x86-32")]
  public void Run_GivenAnOutOfRangeCbyt_WhenHosted_ThenTheResultIsAByte(string platform)
    => Assert.That(FlatTargets.RunOn(platform, _PROGRAM).Replace("\r", ""), Is.EqualTo(_EXPECTED));
}
