namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// VAL of a radix literal on x86-32, x64 and the 6502, held to the DOS build of the same dialect:
/// PowerBASIC 3.x reads <c>&amp;H8000</c>-<c>&amp;HFFFF</c> as a negative INTEGER and
/// <c>&amp;H80000000</c>-<c>&amp;HFFFFFFFF</c> as a negative LONG; PowerBASIC 2.1 (and Turbo Basic)
/// wrap every radix value to sixteen bits.
/// </summary>
[TestFixture]
public sealed class FlatTargetValTests {

  private const string Source = """
    OPEN "RESULT.TXT" FOR OUTPUT AS #1
    PRINT #1, VAL("&HFFFF"); VAL("&H10000"); VAL("&H1FFFF"); VAL("&O777"); VAL("&B101")
    PRINT #1, VAL("&H7FFFFFFF"); VAL("&H80000000"); VAL("&HFFFFFFFF"); VAL("&H100000000")
    PRINT #1, VAL("-&H10"); VAL("&H8000"); VAL("&H18000")
    CLOSE #1
    """;

  [TestCase("x86-32", "pb21")]
  [TestCase("x64", "pb21")]
  [TestCase("6502", "pb21")]
  [TestCase("x86-32", "pb35")]
  [TestCase("x64", "pb35")]
  [TestCase("6502", "pb35")]
  public void Run_GivenRadixVal_ThenItReadsWhatDosReads(string platform, string dialect) {
    var dos = FlatTargetMbfTests.OnDos(dialect, Source);
    Assert.That(dos, Is.Not.Empty, "the DOS build writes RESULT.TXT");
    Assert.That(FlatTargetMbfTests.OnFlat(platform, dialect, Source), Is.EqualTo(dos));
  }

  /// <summary>
  /// GW-BASIC text a line control jumps over is never parsed, by the interpreter or by the DOS build;
  /// the flat targets skip the same lines rather than declining the program (DEADTEXT).
  /// </summary>
  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Run_GivenUnreachableInterpreterText_ThenItCompilesAsOnDos(string platform) {
    const string source = """
      10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
      20 IF -1 GOTO 40
      30 THIS IS ARBITRARY TEXT
      40 PRINT #1, "skipped"
      50 CLOSE #1
      60 SYSTEM
      """;
    var dos = FlatTargetMbfTests.OnDos("gw", source);
    Assert.That(dos, Is.EqualTo("skipped"));
    Assert.That(FlatTargetMbfTests.OnFlat(platform, "gw", source), Is.EqualTo(dos));
  }
}
