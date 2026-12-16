using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// O0298: the equal-length half of a string <c>=</c> / <c>&lt;&gt;</c> compares a WORD at a time.
///
/// <c>rt_strcmpeq</c> already answered unequal lengths without touching a byte; what it then did with
/// equal lengths was a <c>REPE CMPSB</c>. Since the lengths are known equal by that point, the scan
/// can run <c>REPE CMPSW</c> over <c>length &gt;&gt; 1</c> words and finish an odd length with the one
/// trailing byte - half the iterations.
///
/// Ordering may also scan whole words, but must resolve a differing word byte by byte.
///
/// The risk the widening introduces is entirely at the odd/even boundary, so the data below is chosen
/// to sit on it: length 1 (no whole word, the tail byte is the whole comparison), length 3 differing
/// only in the tail byte (the case a word loop alone would miss), length 2 differing in the high byte
/// of the single word, and length 4 differing in the last byte of the second word.
/// </summary>
[TestFixture]
public sealed class StringCompareWideningTests {

  /// <summary>
  /// READ/DATA rather than literals: a folded comparison would never reach the runtime routine, and a
  /// test that silently stopped exercising it would still pass.
  /// </summary>
  private const string Program = """
    DIM a AS STRING, b AS STRING
    DIM i AS INTEGER
    FOR i = 1 TO 8
      READ a
      READ b
      IF a = b THEN PRINT "T"; ELSE PRINT "F";
    NEXT i
    PRINT
    DATA "","", "a","a", "a","b", "ab","ab"
    DATA "ab","ax", "abc","abc", "abc","abX", "abcd","abcE"
    END
    """;

  private static byte[] Compile(string source, bool optimize) => Compile(source, optimize, out _);

  private static byte[] Compile(string source, bool optimize, out CodeGenerator.ListingInfo listing) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    listing = generator.DescribeImage();
    return image;
  }


  /// <summary>
  /// Empty, equal, and unequal at the first byte, at a word's high byte, and at an odd tail byte.
  /// "abc" vs "abX" is the one that matters: it agrees on the whole first word and differs only in
  /// the byte a word loop would leave uncompared.
  /// </summary>
  [TestCase(true)]
  [TestCase(false)]
  public void StringEquality_GivenLengthsAcrossTheOddEvenBoundary_ThenEachComparisonIsRight(bool optimize) =>
    Assert.That(Cpu8086.Run(Compile(Program, optimize)).Output.Trim(), Is.EqualTo("TTFTFTFF"));

  /// <summary>
  /// The optimizer must not change what the program prints - the same assertion the whole battery
  /// rests on, made directly here because this pass rewrites a comparison's inner loop.
  /// </summary>
  [Test]
  public void StringEquality_WhenOptimized_ThenIdenticalToTheUnoptimizedRun() =>
    Assert.That(Cpu8086.Run(Compile(Program, optimize: true)).Output,
      Is.EqualTo(Cpu8086.Run(Compile(Program, optimize: false)).Output));

  /// <summary>
  /// And that the widening is actually in the image. Without this the tests above would keep passing
  /// if the pass silently stopped being emitted - they prove the answers are right, not that the
  /// faster path produced them.
  ///
  /// A bare search for REPE CMPSW (F3 A7) will not do: the emitter already uses it elsewhere
  /// (CodeGenerator.Extras.cs), so it is present either way and the search would pass without the
  /// pass. The loop's own shape is what identifies it - SHR CX,1 (D1 E9), the JZ over the word loop
  /// for a length below two (74 xx), then REPE CMPSW.
  ///
  /// Nor can absence be asserted of the unoptimized build. O0298's page says rt_strcmpeq "lives in
  /// its own trimmed section ... so the faithful build keeps the full three-way compare", but the
  /// bytes measurably ARE in a --dialect pb35 image: dead-code trimming is a Tier 3 pass that only
  /// runs under --optimize, so every faithful image carries the whole runtime including the routines
  /// nothing calls. What the faithful build genuinely keeps is the CALL - its comparisons go to
  /// rt_strcmp - and that is what the self-differential test above pins.
  /// </summary>
  [Test]
  public void StringEquality_WhenOptimized_ThenTheContentScanIsWordWide() {
    var image = Compile(Program, optimize: true);
    var found = false;
    for (var i = 0; i + 6 <= image.Length; ++i)
      if (image[i] == 0xD1 && image[i + 1] == 0xE9 && image[i + 2] == 0x74 && image[i + 4] == 0xF3 && image[i + 5] == 0xA7) {
        found = true;
        break;
      }
    Assert.That(found, Is.True, "expected SHR CX,1 / JZ / REPE CMPSW - the widened equal-length scan");
  }

  private const string OrderingProgram = """
    DIM a AS STRING, b AS STRING
    DIM i AS INTEGER
    FOR i = 1 TO 12
      READ a
      READ b
      IF a < b THEN PRINT "L"; ELSE PRINT "-";
      IF a > b THEN PRINT "G"; ELSE PRINT "-";
      IF a = b THEN PRINT "E"; ELSE PRINT "-";
    NEXT i
    a = CHR$(255) + "a"
    b = CHR$(1) + "z"
    IF a > b THEN PRINT "G"; ELSE PRINT "-";
    PRINT
    DATA "","", "","x", "x","", "a","b"
    DATA "ab","ba", "ba","ab", "ab","ac", "abc","abd"
    DATA "ab","abc", "abc","ab", "abcdef","abcdef", "abcdef","abcdex"
    END
    """;

  [TestCase(true)]
  [TestCase(false)]
  public void StringOrdering_GivenPrefixAndMismatchBoundaries_ThenLexicographic(bool optimize) =>
    Assert.That(Cpu8086.Run(Compile(OrderingProgram, optimize)).Output.Trim(),
      Is.EqualTo("--EL---G-L--L---G-L--L--L---G---EL--G"));

  [Test]
  public void StringOrdering_WhenOptimized_ThenCallsSeparateWideEntry() {
    var image = Compile(OrderingProgram, true, out var optimized);
    Assert.That(optimized.RuntimeLabels.Select(symbol => symbol.Name), Does.Contain("rt_strcmpwide"));
    Assert.That(image.AsSpan().IndexOf(new byte[] { 0xF3, 0xA7 }), Is.GreaterThanOrEqualTo(0));
    Compile(OrderingProgram, false, out var faithful);
    Assert.That(faithful.RuntimeLabels.Select(symbol => symbol.Name), Does.Not.Contain("rt_strcmpwide"));
    Assert.That(faithful.RuntimeLabels.Select(symbol => symbol.Name), Does.Contain("rt_strcmp"));
  }

  private const string DwordProgram = """
    $CPU 80386
    DIM a AS STRING, b AS STRING
    DIM i AS INTEGER
    FOR i = 1 TO 12
      READ a
      READ b
      IF a = b THEN PRINT "T"; ELSE PRINT "F";
    NEXT i
    PRINT
    DATA "","", "a","b", "ab","ab", "abc","abd"
    DATA "abcd","abcd", "abcd","xbcd", "abcd","abcx", "abcde","abcdx"
    DATA "abcdef","abcdex", "abcdefg","abcdefx", "abcdefgh","abcdefgh", "abcd","abcde"
    END
    """;

  [TestCase(true)]
  [TestCase(false)]
  public void StringEquality_GivenDwordAndTailBoundaries_ThenEachComparisonIsRight(bool optimize) {
    var image = Compile(DwordProgram, optimize);
    Assert.That(Cpu8086.Run(image).Output.Trim(), Is.EqualTo("TFTFTFFFFFTF"));
    Assert.That(image.AsSpan().IndexOf(new byte[] { 0xF3, 0x66, 0xA7 }) >= 0, Is.EqualTo(optimize));
  }
}
