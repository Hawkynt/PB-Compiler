using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// A program with $SEGMENTs (#891), built the way PBC 3.50 builds it: each $SEGMENT's procedures in
/// a code segment of their own behind the main one, every procedure far, the runtime and the data
/// in the main segment. The expected output of <see cref="TwoSegments"/> is what the program prints
/// compiled by the genuine PBC 3.50 and run under DOSBox (its PRINTs sent to a file, which is the
/// only change).
/// </summary>
[TestFixture]
public sealed class CodeSegmentTests {

  /// <summary>
  /// Three segments: the main one holds the module body and Ten%; the first $SEGMENT holds Show, which
  /// calls back into the main segment and raises Error 5, which main's ON ERROR catches and resumes at a label of its own, and Pick$, a dense
  /// SELECT CASE; the second holds Twice&amp;, a BYREF argument and a call into the first, and Half!,
  /// whose constants are floats.
  /// </summary>
  internal const string TwoSegments = """
    DECLARE FUNCTION Ten%(BYVAL x%)
    DECLARE SUB Show(BYVAL x%)
    DECLARE FUNCTION Twice&(x&)
    DECLARE FUNCTION Pick$(BYVAL k%)
    DECLARE FUNCTION Half!(BYVAL v!)
    ON ERROR GOTO Trap
    PRINT Ten%(1)
    Show 2
    y& = 5
    PRINT Twice&(y&); y&
    FOR k% = 0 TO 9
      PRINT Pick$(k%);
    NEXT
    PRINT
    PRINT Half!(7)
    Show 0
    PRINT "not here"
    Fin:
    PRINT "end"
    END
    Trap:
    PRINT "trap"; ERR
    RESUME Fin
    FUNCTION Ten%(BYVAL x%)
      Ten% = x% + 10
    END FUNCTION
    $SEGMENT
    SUB Show(BYVAL x%)
      IF x% = 0 THEN ERROR 5
      PRINT "show"; x%; Ten%(x%); 100 \ (x% + 1)
    END SUB
    FUNCTION Pick$(BYVAL k%)
      SELECT CASE k%
        CASE 0: Pick$ = "a"
        CASE 1: Pick$ = "b"
        CASE 2: Pick$ = "c"
        CASE 3: Pick$ = "d"
        CASE 4: Pick$ = "e"
        CASE 5: Pick$ = "f"
        CASE 6: Pick$ = "g"
        CASE 7: Pick$ = "h"
        CASE ELSE: Pick$ = "?"
      END SELECT
    END FUNCTION
    $SEGMENT
    FUNCTION Twice&(x&)
      x& = x& * 2
      Show 3
      Twice& = x& + 1
    END FUNCTION
    FUNCTION Half!(BYVAL v!)
      Half! = v! * 0.5 + 0.25
    END FUNCTION

    """;

  /// <summary>PBC 3.50's output of <see cref="TwoSegments"/>, line by line.</summary>
  internal static readonly string[] TwoSegmentsOracle = [
    " 11 ", "show 2  12  33 ", "show 3  13  25 ", " 11  10 ", "abcdefgh??", " 3.75 ", "trap 5 ", "end",
  ];

  private static (byte[] Image, CodeGenerator Generator) Compile(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    return (generator.EmitExecutable(), generator);
  }

  private static string[] Lines(string output) => output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, true)]
  public void TwoSegments_WhenRun_ThenEveryCallAcrossTheSegmentsReturnsAsUnderPbc350(Dialect dialect, bool optimize) {
    var (image, generator) = Compile(TwoSegments, dialect, optimize);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, cpu.Output);
    Assert.That(Lines(cpu.Output), Is.EqualTo(TwoSegmentsOracle));
  }

  [Test]
  public void DosBox_TwoSegments_ThenItPrintsWhatPbc350sBuildPrints() {
    var (image, generator) = Compile(TwoSegments, Dialect.Pb35, optimize: true);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Lines(DosBoxRunner.Normalize(DosBoxRunner.Run(image))), Is.EqualTo(TwoSegmentsOracle.Select(line => line.TrimEnd())));
  }

  [Test]
  public void DosBox_HundredFiftyFunctions_ThenTheSumIsPbc350s() {
    var (image, generator) = Compile(HundredFiftyFunctions(), Dialect.Pb35, optimize: true);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Lines(DosBoxRunner.Normalize(DosBoxRunner.Run(image))), Is.EqualTo(new[] { "start", "sum 226500" }));
  }

  [Test]
  public void TwoSegments_ThenTheImageIsTheMainSegmentAndTheFarOnesBehindIt() {
    var (image, generator) = Compile(TwoSegments, Dialect.Pb35, optimize: false);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    var header = (image[8] | image[9] << 8) * 16;
    var pages = image[4] | image[5] << 8;
    var lastPage = image[2] | image[3] << 8;
    var loadBytes = (pages - (lastPage == 0 ? 0 : 1)) * 512 + lastPage - header;
    Assert.That(loadBytes, Is.GreaterThan(0x10000), "two far segments follow the full main segment");
    Assert.That(image[6] | image[7] << 8, Is.GreaterThanOrEqualTo(4), "far vectors and bridge calls are relocated");
  }

  /// <summary>
  /// The program of #918, which no single 64 KiB segment holds: 150 functions of twenty LONG
  /// statements each, a $SEGMENT before every thirtieth. PBC 3.50 builds it as six segments,
  /// 133072 bytes of code, and it prints "sum 226500" (to a file under DOSBox, here to the screen).
  /// </summary>
  internal static string HundredFiftyFunctions() {
    var source = new System.Text.StringBuilder();
    for (var i = 0; i < 150; ++i)
      source.Append("DECLARE FUNCTION F").Append(i).Append("&(BYVAL a AS LONG)\n");
    source.Append("PRINT \"start\"\nDIM t AS LONG\n");
    for (var i = 0; i < 150; ++i)
      source.Append("t = t + F").Append(i).Append("&(1)\n");
    source.Append("PRINT \"sum\"; t\nEND\n");
    for (var i = 0; i < 150; ++i) {
      if (i % 30 == 0)
        source.Append("$SEGMENT\n");
      source.Append("FUNCTION F").Append(i).Append("&(BYVAL a AS LONG)\n  LOCAL s&\n");
      for (var j = 0; j < 20; ++j)
        source.Append("  s& = s& + a * ").Append(i + 1 + j).Append(" - ").Append(j).Append('\n');
      source.Append("  F").Append(i).Append("& = s&\nEND FUNCTION\n");
    }
    return source.ToString();
  }

  [TestCase(false)]
  [TestCase(true)]
  public void HundredFiftyFunctions_WhenRun_ThenTheSumIsPbc350s(bool optimize) {
    var (image, generator) = Compile(HundredFiftyFunctions(), Dialect.Pb35, optimize);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, cpu.Output);
    Assert.That(Lines(cpu.Output), Is.EqualTo(new[] { "start", "sum 226500 " }));
  }

  [Test]
  public void HundredFiftyFunctionsWithoutSegments_ThenTheMainSegmentOverflows() {
    var (image, generator) = Compile(HundredFiftyFunctions().Replace("$SEGMENT\n", ""), Dialect.Pb35, optimize: false);
    Assert.That(image, Is.Empty);
    Assert.That(string.Join("; ", generator.Errors), Does.Contain("fit in the single near segment"));
  }

  [Test]
  public void SegmentProgram_AsACom_ThenItIsRefused() {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize("DECLARE SUB S\nS\nEND\n$SEGMENT\nSUB S\nEND SUB\n", "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    var generator = new CodeGenerator(model);
    Assert.That(generator.EmitCom(), Is.Empty);
    Assert.That(string.Join("; ", generator.Errors), Does.Contain("COM file is one segment"));
  }

  /// <summary>
  /// A far procedure reaches the runtime's zero-initialized cells directly - the operand list of a
  /// concatenation, the scratch cell CVI, CVL and CVD answer in - and under the optimizer those lie
  /// behind the main image. Its own jumps shrinking must not move them.
  /// </summary>
  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, true)]
  public void FarProcedure_GivenCellsBehindTheMainImage_ThenItReadsWhatTheRuntimeWrote(Dialect dialect, bool optimize) {
    var (image, generator) = Compile("""
      DECLARE SUB Work(BYVAL n%, a$, b$)
      x$ = "ab": y$ = "cd"
      FOR i% = 1 TO 3
        READ k%
        Work k%, x$, y$
      NEXT
      END
      DATA 1, 2, 4
      $SEGMENT
      SUB Work(BYVAL n%, a$, b$)
        IF n% = 1 THEN PRINT "one"
        IF n% = 2 THEN PRINT "two"
        IF n% > 2 THEN PRINT "many"
        PRINT a$ + b$ + a$ + "!" + b$
        i$ = MKI$(n% + 300): l$ = MKL$(n% + 70000): d$ = MKD$(n% + .5)
        PRINT CVI(i$); CVL(l$); CVD(d$)
        IF n% > 3 THEN Work n% - 3, b$, a$
      END SUB

      """, dialect, optimize);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(image, Has.Length.GreaterThan(0x10000), "the recursion keeps Work in its far segment");

    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, cpu.Output);
    Assert.That(Lines(cpu.Output), Is.EqualTo(new[] {
      "one", "abcdab!cd", " 301  70001  1.5 ",
      "two", "abcdab!cd", " 302  70002  2.5 ",
      "many", "abcdab!cd", " 304  70004  4.5 ",
      "one", "cdabcd!ab", " 301  70001  1.5 ",
    }));
  }

  [Test]
  public void OneSegment_ThenNothingChanges() {
    var (image, generator) = Compile("PRINT 1\nEND\n$SEGMENT\n", Dialect.Pb35, optimize: false);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Lines(Cpu8086.Run(image).Output), Is.EqualTo(new[] { " 1 " }));
  }

  [TestCase("DECLARE SUB S\nS\nEND\n$SEGMENT\nSUB S\nON ERROR GOTO T\nEXIT SUB\nT:\nRESUME NEXT\nEND SUB\n", "handles errors in a far code segment")]
  [TestCase("DECLARE SUB S\nS\nEND\n$SEGMENT\nSUB S\n! nop\nEND SUB\n", "inline assembly")]
  public void SegmentProgram_GivenWhatItCannotBuildYet_ThenItIsRefusedByName(string source, string reason) {
    var (image, generator) = Compile(source, Dialect.Pb35, optimize: false);
    Assert.That(image, Is.Empty);
    Assert.That(string.Join("; ", generator.Errors), Does.Contain(reason));
  }
}
