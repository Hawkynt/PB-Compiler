using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// QWORD on the flat targets: the same programs <see cref="BackendQuadQwordTests"/> runs on x86-16,
/// built for x86-32, x64 and the 6502. Their runtime had no <c>rt_print_u64</c>, so no QWORD could be
/// printed at all, and a float of 2^63 or more converted to a QWORD stored the integer indefinite.
/// </summary>
[TestFixture]
public sealed class FlatTargetQwordTests {

  private static string Lines(string text)
    => string.Join("\n", Vice.Normalize(text).ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd()))
      .Trim('\n', ' ');

  private static string Expected(string text) => Lines(text);

  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Run_GivenQwordsAboveTwoTo63_ThenTheyComputeAndPrintUnsigned(string platform)
    => Assert.That(Lines(FlatTargets.RunOn(platform, BackendQuadQwordTests.QwordProgram)),
      Is.EqualTo(Expected(BackendQuadQwordTests.QwordExpected)));

  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Run_GivenAQwordThroughAFloat_ThenItKeepsItsUnsignedValue(string platform)
    => Assert.That(Lines(FlatTargets.RunOn(platform, BackendQuadQwordTests.QwordFloatProgram)),
      Is.EqualTo(Expected(BackendQuadQwordTests.QwordFloatExpected)));
}
