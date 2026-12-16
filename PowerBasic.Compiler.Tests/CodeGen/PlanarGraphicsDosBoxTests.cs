using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// Independent SCREEN-12 framebuffer differential. The drawing executable CHAINs directly to a
/// second unoptimized executable via DOS EXEC, without returning to DOSBox's command shell (which
/// may restore text mode and clear the graphics framebuffer). The capture has no SCREEN statement
/// and checks BIOS mode before reading the subject's framebuffer.
/// </summary>
[TestFixture, Category("Slow")]
[NonParallelizable]
public sealed class PlanarGraphicsDosBoxTests {
  private static byte[] Compile(string source, bool optimize) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, Container = DosContainer.Exe };
    var image = generator.EmitExecutable();
    Assert.Multiple(() => {
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      Assert.That(generator.BackendDeclines, Is.Empty);
    });
    return image;
  }

  private static readonly string _scene = """
    $CPU 8086
    SCREEN 12

    LINE (8,8)-(95,31),3,BF
    LINE (8,40)-(120,80),12,,&HAAAA
    LINE (120,80)-(8,100),5,,&HF0F0
    CIRCLE (180,80),25,9
    LINE (220,20)-(300,100),14,B
    PAINT (250,50),6,14
    DRAW "C11 BM100,150 R32 D16 L20 U8"

    DIM s%(400)
    LINE (320,20)-(383,35),10,BF
    LINE (328,24)-(359,31),2,BF
    GET (320,20)-(383,35),s%(0)

    LINE (400,20)-(463,35),5,BF
    PUT (400,20),s%(0),PSET
    LINE (400,50)-(463,65),5,BF
    PUT (400,50),s%(0),PRESET
    LINE (400,80)-(463,95),5,BF
    PUT (400,80),s%(0),AND
    LINE (400,110)-(463,125),5,BF
    PUT (400,110),s%(0),OR
    LINE (400,140)-(463,155),5,BF
    PUT (400,140),s%(0),XOR

    ' Force the odd-width/unaligned four-plane GET and PUT fallbacks through
    ' multiple rows; the independent framebuffer sampler probes both regions.
    LINE (321,160)-(331,168),9,BF
    LINE (324,162)-(328,166),14,BF
    GET (321,160)-(331,168),s%(0)
    LINE (440,160)-(450,168),1,BF
    PUT (440,160),s%(0),PSET
    CHAIN "T1.EXE"
    """;

  private static readonly byte[] _capture = Compile("""
    OPEN "R.TXT" FOR OUTPUT AS #1
    DEF SEG = &H40
    PRINT #1, PEEK(&H49);
    DEF SEG
    PRINT #1, POINT(20,20); POINT(205,80); POINT(250,50); POINT(132,150);
    PRINT #1, POINT(336,28); POINT(416,28); POINT(416,58); POINT(416,88);
    PRINT #1, POINT(416,118); POINT(416,148)
    PRINT #1, POINT(321,160); POINT(325,164); POINT(331,168);
    PRINT #1, POINT(440,160); POINT(444,164); POINT(450,168)
    FOR y% = 0 TO 188 STEP 4
      FOR x% = 0 TO 500 STEP 4
        PRINT #1, POINT(x%,y%);
      NEXT x%
      PRINT #1,
    NEXT y%
    CLOSE #1
    END
    """, optimize: false);

  private static string Capture(bool optimize) {
    var subject = Compile(_scene, optimize);
    var files = DosBoxRunner.RunUnredirectedSequenceWithFiles(
      [subject, _capture], ["R.TXT"], chainFromFirst: true);
    Assert.That(files.TryGetValue("R.TXT", out var result), Is.True, "capture program did not create R.TXT");
    return DosBoxRunner.Normalize(result!);
  }

  [Test]
  public void Execute_GivenMixedPlanarScene_ThenOptimizedFramebufferMatchesBiosReferenceReadback() {
    var baseline = Capture(optimize: false);
    var optimized = Capture(optimize: true);

    Assert.That(optimized, Is.EqualTo(baseline),
      "optimized Mode-12 primitives must leave the same DOSBox VGA framebuffer as BIOS/per-pixel paths");

    var values = optimized.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
      .Select(int.Parse)
      .ToArray();
    Assert.Multiple(() => {
      Assert.That(values.Length, Is.GreaterThan(5000), "the oracle must sample a broad framebuffer region");
      Assert.That(values[0], Is.EqualTo(0x12),
        "DOS EXEC must preserve SCREEN 12; the DOS shell may reset it between separate commands");
      Assert.That(values.Skip(1).Take(10), Is.EqualTo(new[] { 3, 9, 6, 11, 2, 2, 13, 0, 7, 7 }),
        "anchor samples exercise fill, circle, PAINT, DRAW and every PUT verb");
      Assert.That(values.Skip(11).Take(6), Is.EqualTo(new[] { 9, 14, 9, 9, 14, 9 }),
        "independent probes cover odd-width, unaligned, multi-row GET/PUT");
      Assert.That(values.Skip(1).All(v => v is >= 0 and <= 15), Is.True,
        "the leading 18 is the BIOS mode 12h marker, not a pixel color");
    });
  }

  private static int[] Run(string source, bool isOptimized, Dialect dialect = Dialect.Pb36, bool console = false) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = isOptimized, Container = DosContainer.Exe };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendDeclines, Is.Empty);
    var files = console ? DosBoxRunner.RunUnredirectedWithFiles(image, ["RESULT.TXT"])
      : DosBoxRunner.RunWithFiles(image, ["RESULT.TXT"]).Files;
    Assert.That(files.ContainsKey("RESULT.TXT"), Is.True);
    return files["RESULT.TXT"].Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
      .Select(int.Parse).ToArray();
  }

  [TestCase(7, false)]
  [TestCase(7, true)]
  [TestCase(8, false)]
  [TestCase(8, true)]
  [TestCase(9, false)]
  [TestCase(9, true)]
  [TestCase(12, false)]
  [TestCase(12, true)]
  public void GetPut_GivenAnUnalignedFourPlaneSprite_WhenTransferred_ThenPreservesLayoutAndVerbs(
      int mode, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      DIM s%(100)
      PSET (5,5),1
      PSET (6,5),2
      PSET (7,5),4
      PSET (8,5),8
      PSET (5,6),15
      GET (8,6)-(5,5),s%(0)
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,s%(0);s%(1);s%(2);s%(3);s%(4);s%(5);s%(6);s%(7);s%(8);s%(9)
      PUT (21,20),s%(0),PSET
      PRINT #1,POINT(21,20);POINT(22,20);POINT(23,20);POINT(24,20);POINT(21,21)
      PSET (31,20),3
      PUT (31,20),s%(0),XOR
      PRINT #1,POINT(31,20)
      PUT (31,20),s%(0),XOR
      PRINT #1,POINT(31,20)
      PUT (31,20),s%(0),AND
      PRINT #1,POINT(31,20)
      PUT (31,20),s%(0),OR
      PRINT #1,POINT(31,20)
      PUT (31,20),s%(0),PRESET
      PRINT #1,POINT(31,20)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] {
      4, 2, 128, 64, 32, 16, 128, 128, 128, 128, 1, 2, 4, 8, 15, 2, 3, 1, 1, 14,
    }));
  }

  [TestCase(2, 639, 199, 1, false)]
  [TestCase(8, 639, 199, 6, true)]
  [TestCase(9, 639, 349, 6, false)]
  [TestCase(9, 639, 349, 6, true)]
  [TestCase(11, 639, 479, 1, false)]
  public void Paint_GivenABorderAtThePhysicalEdge_WhenSeeded_ThenFillsBeyondMode13Dimensions(
      int mode, int right, int bottom, int color, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      LINE ({right - 6},{bottom - 6})-({right},{bottom}),1,B
      PAINT ({right - 3},{bottom - 3}),{color},1
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT({right - 5},{bottom - 5});POINT({right - 1},{bottom - 1});
      PRINT #1,POINT({right},{bottom});POINT({right - 7},{bottom - 7})
      CLOSE #1
      END
      """;
    // A one-bit mode uses the border color as the paint color.
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { color, color, 1, 0 }));
  }

  [TestCase(13, 319, 199, false)]
  [TestCase(13, 319, 199, true)]
  [TestCase(12, 639, 479, false)]
  [TestCase(12, 639, 479, true)]
  public void Pixel_GivenAnOffscreenCoordinate_WhenDrawnOrRead_ThenClipsInsteadOfWrapping(
      int mode, int right, int bottom, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      PSET (0,1),3
      PSET ({right},0),4
      PSET ({right + 1},0),7
      PSET (-1,1),7
      x% = {right + 1}
      y% = {bottom + 1}
      PSET (x%,0),8
      PSET (0,y%),8
      LINE (-2,2)-(2,2),9
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(0,1);POINT({right},0);POINT({right},1);POINT(0,2);POINT(2,2)
      PRINT #1,POINT(-1,1);POINT({right + 1},0);POINT(0,y%);POINT(x%,0)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 3, 4, 0, 9, 9, -1, -1, -1, -1 }));
  }

  [TestCase(7, 319, false)]
  [TestCase(8, 639, true)]
  [TestCase(9, 639, false)]
  [TestCase(12, 639, true)]
  [TestCase(13, 319, false)]
  [TestCase(13, 319, true)]
  public void GetPut_GivenAnInvalidRectangleOrHeader_WhenResumed_ThenReportsErrorBeforeWriting(
      int mode, int right, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      DIM s%(100)
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      ON ERROR RESUME NEXT
      s%(0)=123
      GET (-1,0)-(1,0),s%(0)
      PRINT #1,ERR;s%(0)
      ERRCLEAR
      PSET (5,5),1
      PSET (6,5),2
      GET (5,5)-(6,5),s%(0)
      PSET ({right},2),3
      PUT ({right},2),s%(0),PSET
      PRINT #1,ERR;POINT({right},2)
      ERRCLEAR
      s%(0)=0
      PUT (5,5),s%(0),PSET
      PRINT #1,ERR;POINT(5,5)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 5, 123, 5, 3, 5, 1 }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Put_GivenAPackedWidthNotDivisibleByEight_ThenRejectsTheHeader(bool isOptimized) {
    const string source = """
      SCREEN 13
      DIM s%(10)
      s%(0)=9
      s%(1)=1
      s%(2)=7
      PSET (5,5),3
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      ON ERROR RESUME NEXT
      PUT (5,5),s%(0),PSET
      PRINT #1,ERR;POINT(5,5)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 5, 3 }));
  }

  [TestCase(13, false)]
  [TestCase(13, true)]
  [TestCase(12, false)]
  [TestCase(12, true)]
  [TestCase(8, true)]
  public void View_GivenRelativeAndAbsoluteViewports_WhenDrawing_ThenClipsAndTranslates(
      int mode, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      VIEW (20,30)-(30,40),2,3
      PSET (0,0),4
      LINE (-2,1)-(12,1),5
      PAINT (5,5),6,5
      PRINT #1,POINT(0,0);POINT(10,1);POINT(5,5);POINT(-1,1);POINT(11,1)
      VIEW SCREEN (20,30)-(30,40)
      PSET (29,39),7
      PSET (0,0),8
      PRINT #1,POINT(29,39);POINT(0,0)
      VIEW
      PRINT #1,POINT(20,30);POINT(20,31);POINT(30,31);POINT(19,31);POINT(31,31);POINT(0,0)
      SCREEN {mode}
      PRINT #1,POINT(29,39)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] {
      4, 5, 6, -1, -1, 7, -1, 4, 5, 5, 3, 3, 0, 7,
    }));
  }

  [TestCase(13, false)]
  [TestCase(12, true)]
  public void View_GivenASpriteCrossingTheViewportEdge_ThenRaisesWithoutWriting(
      int mode, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      DIM s%(100)
      VIEW (20,30)-(30,40)
      PSET (0,0),4
      PSET (1,0),5
      GET (0,0)-(1,0),s%(0)
      PUT (5,5),s%(0),PSET
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(5,5);POINT(6,5)
      ON ERROR RESUME NEXT
      PUT (10,5),s%(0),PSET
      PRINT #1,ERR;POINT(10,5)
      ERRCLEAR
      GET (0,0)-(11,0),s%(0)
      PRINT #1,ERR
      ERRCLEAR
      VIEW (-1,0)-(30,40)
      PRINT #1,ERR;POINT(5,5)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 4, 5, 5, 0, 5, 5, 4 }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Screen_GivenInvalidPages_ThenDoesNotChangeModeOrViewport(bool optimize) {
    const string source = """
      SCREEN 7,0,1,1
      VIEW (20,30)-(40,50)
      PSET (5,5),6
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      ON ERROR RESUME NEXT
      SCREEN 7,0,8,0
      PRINT #1,ERR;POINT(5,5)
      ERRCLEAR
      SCREEN 13,0,1,0
      PRINT #1,ERR;POINT(5,5)
      ERRCLEAR
      SCREEN 12,0,0,1
      PRINT #1,ERR;POINT(5,5)
      DEF SEG = &H40
      PRINT #1,PEEK(&H49);PEEK(&H62)
      DEF SEG
      VIEW
      PRINT #1,POINT(25,35);POINT(5,5)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize), Is.EqualTo(new[] { 5, 6, 5, 6, 5, 6, 13, 1, 6, 0 }));
  }

  [TestCase(7, 7, false)]
  [TestCase(7, 7, true)]
  [TestCase(8, 3, true)]
  [TestCase(9, 1, false)]
  [TestCase(9, 1, true)]
  public void Screen_GivenSeparateActiveAndVisualPages_WhenDrawing_ThenPagesRemainIndependent(
      int mode, int lastPage, bool isOptimized) {
    var source = $"""
      SCREEN {mode},0,0,0
      DIM s%(100)
      PSET (5,5),4
      SCREEN {mode},0,{lastPage},0
      PSET (5,5),7
      LINE (10,10)-(14,14),3,B
      PAINT (12,12),6,3
      GET (5,5)-(5,5),s%(0)
      SCREEN {mode},0,0,{lastPage}
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(5,5);POINT(12,12)
      DEF SEG = &H40
      PRINT #1,PEEK(&H62)
      DEF SEG
      PUT (6,5),s%(0),PSET
      PRINT #1,POINT(6,5)
      SCREEN {mode},0,{lastPage},0
      PRINT #1,POINT(5,5);POINT(12,12);POINT(6,5)
      ON ERROR RESUME NEXT
      SCREEN {mode},0,{lastPage + 1},0
      PRINT #1,ERR;POINT(5,5)
      ERRCLEAR
      SCREEN {mode},0,-1,0
      PRINT #1,ERR;POINT(5,5)
      ERRCLEAR
      SCREEN {mode},0,,-1
      PRINT #1,ERR;POINT(5,5)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 4, 0, lastPage, 7, 7, 6, 0, 5, 7, 5, 7, 5, 7 }));
  }

  [TestCase(1, 2, 3, 10, 0x6C, false)]
  [TestCase(1, 2, 3, 10, 0x6C, true)]
  [TestCase(2, 1, 1, 5, 0xA8, false)]
  [TestCase(11, 1, 1, 5, 0xA8, true)]
  public void GetPut_GivenASinglePlaneSprite_WhenTransferred_ThenPacksPixelsAndMasksPreset(
      int mode, int bits, int mask, int widthInBits, int firstByte, bool isOptimized) {
    var second = bits == 2 ? 2 : 0;
    var source = $"""
      SCREEN {mode}
      DIM s%(100)
      PSET (5,5),1
      PSET (6,5),{second}
      PSET (7,5),{mask}
      PSET (9,5),1
      PSET (5,6),{mask}
      GET (5,5)-(9,6),s%(0)
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,s%(0);s%(1);s%(2)
      PUT (20,20),s%(0),PSET
      PRINT #1,POINT(20,20);POINT(21,20);POINT(22,20);POINT(24,20);POINT(20,21)
      PUT (30,20),s%(0),PRESET
      PRINT #1,POINT(30,20);POINT(31,20);POINT(32,20)
      CLOSE #1
      END
      """;
    var word = bits == 2 ? firstByte | 0x4000 : firstByte | 0x8000;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] {
      widthInBits, 2, unchecked((short)word), 1, second, mask, 1, mask, mask ^ 1, mask ^ second, 0,
    }));
  }

  [TestCase(13, false)]
  [TestCase(13, true)]
  [TestCase(12, false)]
  [TestCase(12, true)]
  public void GetPut_GivenInsufficientRemainingArrayStorage_ThenRejectsBeforeAnyTransfer(
      int mode, bool isOptimized) {
    var width = mode == 13 ? 16 : 2;
    var source = $"""
      SCREEN {mode}
      DIM s%(4)
      s%(3)=123
      s%(4)=456
      ON ERROR RESUME NEXT
      GET (0,0)-(1,0),s%(3)
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,ERR;s%(3);s%(4)
      ERRCLEAR
      s%(3)={width}
      s%(4)=1
      PSET (5,5),3
      PUT (5,5),s%(3),PSET
      PRINT #1,ERR;POINT(5,5)
      ERRCLEAR
      PUT (5,5),s%(4),PSET
      PRINT #1,ERR;POINT(5,5)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 5, 123, 456, 5, 3, 5, 3 }));
  }

  [TestCase(13, false)]
  [TestCase(12, true)]
  [TestCase(7, true)]
  public void Cls_GivenAGraphicsViewport_WhenCleared_ThenPreservesOutsideUntilClsZero(
      int mode, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      PSET (5,5),4
      VIEW (10,10)-(20,20),3,5
      CLS
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(0,0);POINT(10,10);POINT(-1,0)
      VIEW
      PRINT #1,POINT(5,5);POINT(9,10)
      VIEW (10,10)-(20,20)
      PSET (3,3),7
      CLS 1
      PRINT #1,POINT(3,3)
      CLS 0
      PRINT #1,POINT(0,0);POINT(-1,0)
      VIEW
      PRINT #1,POINT(5,5);POINT(9,10)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 0, 0, -1, 4, 5, 0, 0, -1, 0, 0 }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void PCopy_GivenTwoGraphicsPagesAndAViewport_WhenCopied_ThenCopiesTheEntirePage(bool isOptimized) {
    const string source = """
      SCREEN 7,0,0,0
      PSET (5,5),4
      PSET (319,199),9
      SCREEN 7,0,1,0
      PSET (5,5),7
      PSET (0,0),3
      VIEW (10,10)-(20,20)
      PCOPY 0,1
      VIEW
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(5,5);POINT(319,199);POINT(0,0)
      SCREEN 7,0,0,0
      PRINT #1,POINT(5,5);POINT(319,199)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized, Dialect.Qb45), Is.EqualTo(new[] { 4, 9, 0, 4, 9 }));
  }

  [TestCase(1, 3, 1, 2, "CHR$(&H66)+CHR$(&H99)", false)]
  [TestCase(2, 1, 1, 0, "CHR$(&HAA)+CHR$(&H55)", true)]
  [TestCase(7, 15, 1, 2, "CHR$(&HAA)+CHR$(&H55)+CHR$(0)+CHR$(0)+CHR$(&H55)+CHR$(&HAA)+CHR$(0)+CHR$(0)", false)]
  [TestCase(12, 15, 1, 2, "CHR$(&HAA)+CHR$(&H55)+CHR$(0)+CHR$(0)+CHR$(&H55)+CHR$(&HAA)+CHR$(0)+CHR$(0)", true)]
  [TestCase(13, 15, 1, 1, "CHR$(1)+CHR$(2)", true)]
  public void Paint_GivenATile_WhenFilling_ThenRepeatsPhysicalPatternWithinBorder(
      int mode, int border, int first, int second, string tile, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      VIEW (5,5)-(25,25)
      LINE (0,0)-(20,20),{border},B
      t$={tile}
      PAINT (6,6),t$,{border}
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(3,3);POINT(4,3);POINT(3,4);POINT(4,4);POINT(0,0)
      VIEW
      PRINT #1,POINT(4,8)
      CLOSE #1
      END
      """;
    var otherRow = first == second ? 2 : second;
    var otherColumn = first == second ? 2 : first;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { first, second, otherRow, otherColumn, border, 0 }));
  }

  [TestCase(1, 1, 3, 85, false)]
  [TestCase(13, 5, 15, 5, true)]
  public void Paint_GivenMatchingSpan_ThenStopsUnlessItIsTheBackgroundSlice(
    int mode, int ink, int border, int tile, bool optimize) {
    var source = $"""
      SCREEN {mode}
      LINE (0,0)-(12,12),{border},B
      LINE (1,6)-(11,6),{ink}
      PAINT (6,3),CHR$({tile}),{border}
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(6,5);POINT(6,6);POINT(6,7)
      PAINT (6,3),CHR$({tile}),{border},CHR$({tile})
      PRINT #1,POINT(6,5);POINT(6,6);POINT(6,7);POINT(0,6)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize), Is.EqualTo(new[] { ink, ink, 0, ink, ink, ink, border }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Paint_GivenMatchingPlanarSpan_ThenStopsBeforeUnpaintedRegion(bool optimize) {
    const string source = """
      SCREEN 12
      LINE (0,0)-(12,12),15,B
      LINE (1,6)-(11,6),1
      PAINT (6,3),CHR$(255)+CHR$(0)+CHR$(0)+CHR$(0),15
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(6,5);POINT(6,6);POINT(6,7);POINT(0,6)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize), Is.EqualTo(new[] { 1, 1, 0, 15 }));
  }

  [TestCase(1, 4)]
  [TestCase(2, 2)]
  [TestCase(12, 16)]
  [TestCase(13, 256)]
  public void Paint_GivenInvalidPaletteOrTile_WhenResumed_ThenReportsErrorBeforePainting(int mode, int invalid) {
    var source = $"""
      SCREEN {mode}
      VIEW (0,0)-(8,8)
      ON ERROR RESUME NEXT
      PAINT (3,3),{invalid},1
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,ERR;POINT(3,3)
      ERRCLEAR
      PAINT (3,3),0,{invalid}
      PRINT #1,ERR;POINT(3,3)
      ERRCLEAR
      PAINT (3,3),"",1
      PRINT #1,ERR;POINT(3,3)
      ERRCLEAR
      PAINT (3,3),CHR$(1),1,""
      PRINT #1,ERR;POINT(3,3)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, true), Is.EqualTo(new[] { 5, 0, 5, 0, 5, 0, 5, 0 }));
  }

  [TestCase(1, 40, false)]
  [TestCase(2, 20, true)]
  [TestCase(7, 40, true)]
  [TestCase(8, 20, false)]
  [TestCase(9, 35, true)]
  [TestCase(12, 48, false)]
  [TestCase(13, 40, true)]
  public void Circle_GivenMicrosoftDefaultAspect_ThenUsesPhysicalModeGeometry(
    int mode, int verticalRadius, bool optimize) {
    var source = $"""
      SCREEN {mode}
      CIRCLE (60,60),48,1
      CIRCLE (180,60),48,1,,,1
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(108,60);POINT(12,60);POINT(60,60-{verticalRadius});POINT(60,60+{verticalRadius})
      PRINT #1,POINT(60,60-{verticalRadius}-1);POINT(60,60);POINT(228,60);POINT(180,12)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize, Dialect.Qb45), Is.EqualTo(new[] { 1, 1, 1, 1, 0, 0, 1, 1 }));
  }

  [TestCase(13, 256, false)]
  [TestCase(12, 16, true)]
  public void Circle_GivenInvalidParameters_ThenRaisesBeforeDrawingAndPreservesCursor(
    int mode, int invalidColor, bool optimize) {
    var source = $"""
      SCREEN {mode}
      PSET (7,8),1
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      ON ERROR RESUME NEXT
      CIRCLE (60,60),-10,2
      PRINT #1,ERR;POINT(0);POINT(1)
      ERRCLEAR
      CIRCLE (60,60),10,{invalidColor}
      PRINT #1,ERR;POINT(0);POINT(1)
      ERRCLEAR
      CIRCLE (60,60),10,2,0,7
      PRINT #1,ERR;POINT(0);POINT(1)
      ERRCLEAR
      CIRCLE (60,60),10,2,-7,1
      PRINT #1,ERR;POINT(0);POINT(1)
      ERRCLEAR
      CIRCLE (60,60),10,2,,,0
      PRINT #1,ERR;POINT(0);POINT(1)
      ERRCLEAR
      CIRCLE (60,60),10,2,,,-1
      PRINT #1,ERR;POINT(0);POINT(1)
      ERRCLEAR
      PRINT #1,POINT(70,60);POINT(60,50);POINT(7,8)
      CIRCLE (60,60),10,3,,,1
      PRINT #1,ERR;POINT(70,60);POINT(60,50)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize), Is.EqualTo(new[] {
      5, 7, 8, 5, 7, 8, 5, 7, 8, 5, 7, 8, 5, 7, 8, 5, 7, 8, 0, 0, 1, 0, 3, 3,
    }));
  }

  [TestCase(13, false)]
  [TestCase(12, true)]
  public void Circle_GivenAnArcCrossingAngleZero_WhenDrawn_ThenIncludesBothEndsAndRightHalf(
    int mode, bool optimize) {
    var source = $"""
      SCREEN {mode}
      CIRCLE (60,60),20,9,4.712389,1.5707963,.5
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(60,70);POINT(80,60);POINT(60,50);POINT(40,60);POINT(60,60)
      PRINT #1,POINT(0);POINT(1)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize), Is.EqualTo(new[] { 9, 9, 9, 0, 0, 60, 60 }));
  }

  [TestCase(13, true)]
  [TestCase(12, false)]
  public void Circle_GivenNegativeArcAngles_ThenDrawsOnlyRequestedRadii(int mode, bool optimize) {
    var source = $"""
      SCREEN {mode}
      CIRCLE (60,60),20,9,-.0001,-1.5707963,.5
      CIRCLE (120,60),20,7,0,-1.5707963,.5
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(60,60);POINT(70,60);POINT(60,55);POINT(40,60);POINT(60,65)
      PRINT #1,POINT(120,60);POINT(130,60);POINT(120,55);POINT(140,60)
      PRINT #1,POINT(0);POINT(1)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize), Is.EqualTo(new[] { 9, 9, 9, 0, 0, 7, 0, 7, 7, 120, 60 }));
  }

  [TestCase(13, false)]
  [TestCase(12, true)]
  public void Circle_GivenDrawAndInvalidArguments_ThenRetainsBothCursors(int mode, bool optimize) {
    var source = $"""
      SCREEN {mode}
      VIEW (20,30)-(40,50)
      WINDOW SCREEN (0,0)-(20,20)
      PSET (5,5),4
      DRAW "BM12,12"
      ON ERROR RESUME NEXT
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      CIRCLE (6,6),-1,2
      PRINT #1,ERR;POINT(0);POINT(1);POINT(2);POINT(3)
      ERRCLEAR
      CIRCLE (6,6),2,2,,,0
      PRINT #1,ERR;POINT(0);POINT(1);POINT(2);POINT(3)
      ERRCLEAR
      CIRCLE STEP(1,1),2,3,,,1
      PRINT #1,ERR;POINT(0);POINT(1);POINT(2);POINT(3);POINT(8,6)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize),
      Is.EqualTo(new[] { 5, 12, 12, 5, 5, 5, 12, 12, 5, 5, 0, 6, 6, 6, 6, 3 }));
  }

  [TestCase(13, false)]
  [TestCase(12, true)]
  public void Step_GivenWindowAndDraw_WhenUsingRelativePoints_ThenUsesLogicalCursor(int mode, bool optimize) {
    var source = $"""
      SCREEN {mode}
      VIEW (20,30)-(40,50)
      WINDOW (0,0)-(20,20)
      PSET (5,5),4
      DRAW "BM12,12"
      DRAW "C9 R2"
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(0);POINT(1);POINT(2);POINT(3)
      PSET STEP(2,3),5
      PRINT #1,POINT(7,8);POINT(2);POINT(3)
      CIRCLE STEP(0,0),2,7,,,1
      PRINT #1,POINT(9,8);POINT(2);POINT(3)
      LINE STEP(1,1)-STEP(2,0),6
      PRINT #1,POINT(9,9);POINT(2);POINT(3)
      DRAW "BM1,1"
      LINE -(12,9),8
      PRINT #1,POINT(11,9);POINT(2);POINT(3)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize),
      Is.EqualTo(new[] { 14, 12, 5, 5, 5, 7, 8, 7, 7, 8, 6, 10, 9, 8, 12, 9 }));
  }

  [TestCase(13, true)]
  [TestCase(12, false)]
  public void Step_GivenSpriteAndFill_WhenUsingRelativePoints_ThenMapsBothCornersAndSeed(int mode, bool optimize) {
    var source = $"""
      SCREEN {mode}
      VIEW (20,30)-(40,50)
      WINDOW (0,0)-(20,20)
      DIM s%(100)
      LINE (8,9)-(10,9),6
      PSET (7,8),1
      GET STEP(1,1)-STEP(2,0),s%(0)
      PSET (2,2),1
      PUT STEP(3,1),s%(0),PSET
      LINE (14,14)-(18,18),3,B
      PSET (15,15),0
      PAINT STEP(1,1),4,3
      PSET (1,1),5
      PRESET STEP(0,0),0
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(5,3);POINT(7,3);POINT(8,3);POINT(16,16);POINT(14,14);POINT(1,1)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize), Is.EqualTo(new[] { 6, 6, 0, 4, 3, 0 }));
  }

  [TestCase(13, false)]
  [TestCase(12, true)]
  public void Window_GivenRealCoordinates_WhenMapping_ThenUsesViewportAndAxisDirection(int mode, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      VIEW (20,30)-(40,50)
      WINDOW (-1,-1)-(1,1)
      PSET (-.5,.5),4
      LINE (-1,-1)-(1,-1),5
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(-.5,.5);POINT(0,-1);POINT(2,0)
      ON ERROR RESUME NEXT
      WINDOW (0,0)-(0,1)
      PRINT #1,ERR;POINT(-.5,.5)
      WINDOW SCREEN (1,1)-(-1,-1)
      PSET (.5,.5),6
      PRINT #1,POINT(.5,.5)
      WINDOW
      PRINT #1,POINT(5,5);POINT(15,15);POINT(10,20)
      VIEW
      PRINT #1,POINT(25,35);POINT(35,45)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 4, 5, -1, 5, 4, 6, 4, 6, 5, 4, 6 }));
  }

  [TestCase(13, true)]
  [TestCase(12, false)]
  public void Window_GivenCartesianSprite_WhenPut_ThenAnchorsAtTheLowerLeft(int mode, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      VIEW SCREEN (20,30)-(40,50)
      WINDOW (0,0)-(20,20)
      DIM s%(100)
      PSET (1,19),4
      PSET (1,18),5
      GET (1,19)-(1,18),s%(0)
      PUT (10,5),s%(0),PSET
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(10,6);POINT(10,5);POINT(10,4)
      WINDOW
      PRINT #1,POINT(30,44);POINT(30,45)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { 4, 5, 0, 4, 5 }));
  }

  [TestCase(1, 4)]
  [TestCase(12, 16)]
  public void View_GivenReversedCornersAndInvalidColors_ThenNormalizesAndPreservesOnError(int mode, int invalid) {
    var source = $"""
      SCREEN {mode}
      VIEW (30,40)-(20,30),2
      PSET (0,0),3
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(0,0);POINT(10,10)
      ON ERROR RESUME NEXT
      VIEW (0,0)-(10,10),{invalid}
      PRINT #1,ERR;POINT(0,0)
      ERRCLEAR
      VIEW (0,0)-(10,10),,-1
      PRINT #1,ERR;POINT(0,0)
      VIEW
      PRINT #1,POINT(20,30);POINT(0,0)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, true), Is.EqualTo(new[] { 3, 2, 5, 3, 5, 3, 3, 0 }));
  }

  [Test]
  public void Paint_GivenABackgroundSlice_ThenRepaintsAndRejectsThreeMatchingRows() {
    const string source = """
      SCREEN 1
      LINE (0,0)-(12,12),3,B
      PAINT (6,6),2,3
      PAINT (6,6),CHR$(&H55)+CHR$(&HAA),3,CHR$(&HAA)
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT(2,2);POINT(2,3)
      ON ERROR RESUME NEXT
      PAINT (6,6),CHR$(&HAA)+CHR$(&HAA)+CHR$(&HAA)+CHR$(&H55),3,CHR$(&HAA)
      PRINT #1,ERR;POINT(2,2);POINT(2,3)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, true), Is.EqualTo(new[] { 1, 2, 5, 1, 2 }));
  }

  [TestCase(13, false)]
  [TestCase(12, true)]
  public void PmapAndPoint_GivenAWindow_ThenMapBothDirectionsWithoutMovingCursor(int mode, bool optimize) {
    var source = $"""
      SCREEN {mode}
      VIEW (20,30)-(40,50)
      WINDOW (-1,-1)-(1,1)
      PSET (-.5,.5),4
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,PMAP(-.5,0);PMAP(.5,1);PMAP(5,2)*100;PMAP(5,3)*100
      PRINT #1,POINT(0);POINT(1);POINT(2)*100;POINT(3)*100
      LINE -(.5,-.5),6
      PRINT #1,POINT(0);POINT(1);POINT(2)*100;POINT(3)*100
      WINDOW SCREEN (-1,-1)-(1,1)
      PRINT #1,PMAP(.5,1);PMAP(15,3)*100
      WINDOW
      PRINT #1,PMAP(7,0);PMAP(7,2);POINT(0);POINT(2)
      ON ERROR RESUME NEXT
      a=PMAP(1,4)
      PRINT #1,ERR
      ON ERROR GOTO 0
      ON ERROR RESUME NEXT
      a=POINT(-1)
      PRINT #1,ERR
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize, Dialect.Qb45), Is.EqualTo(new[] {
      5, 5, -50, 50, 5, 5, -50, 50, 15, 15, 50, -50, 15, 50, 7, 7, 15, 15, 5, 5,
    }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Screen_GivenTextColors_WhenPrintingAndScrolling_ThenPreservesPageAttributes(bool optimize) {
    const string source = """
      SCREEN 0,0,0,0
      COLOR 7,0
      CLS 0
      PRINT "A";
      SCREEN 0,0,1,0
      COLOR 18,2
      CLS 0
      PRINT "B";
      COLOR ,3
      PRINT "C";
      COLOR 4
      PRINT "D";
      VIEW PRINT 2 TO 3
      LOCATE 3,1
      PRINT "E"
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,SCREEN(1,1,1);SCREEN(1,2,1);SCREEN(1,3,1)
      PRINT #1,SCREEN(2,1);SCREEN(2,1,1);SCREEN(3,1,1)
      CLS 2
      PRINT #1,SCREEN(2,1);SCREEN(2,1,1);SCREEN(1,1,1)
      ON ERROR GOTO BadColor
      COLOR 5,8
      LOCATE 1,4
      PRINT "F";
      PRINT #1,e%;SCREEN(1,4,1)
      SCREEN 0,0,0,0
      PRINT #1,SCREEN(1,1);SCREEN(1,1,1)
      CLOSE #1
      END
      BadColor:
      e%=ERR
      RESUME NEXT
      """;
    Assert.That(Run(source, optimize, Dialect.Qb45, console: true), Is.EqualTo(new[] {
      162, 178, 52, 69, 52, 52, 32, 52, 162, 5, 52, 65, 7,
    }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Screen_GivenSeparateTextPages_WhenPrintingAndClearing_ThenUsesActivePage(bool optimize) {
    const string source = """
      SCREEN 0,0,0,0
      CLS 0
      LOCATE 1,1
      PRINT "A";
      SCREEN 0,0,1,0
      CLS 0
      LOCATE 1,1
      PRINT "B";
      LOCATE 5,1
      PRINT "C";
      VIEW PRINT 2 TO 4
      LOCATE 4,1
      PRINT "D"
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,SCREEN(1,1);SCREEN(3,1);SCREEN(4,1);SCREEN(5,1);CSRLIN
      CLS 2
      PRINT #1,SCREEN(1,1);SCREEN(3,1);SCREEN(5,1);CSRLIN
      DEF SEG = &H40
      PRINT #1,PEEK(&H62)
      DEF SEG
      SCREEN 0,0,0,0
      PRINT #1,SCREEN(1,1);SCREEN(5,1)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize, Dialect.Qb45, console: true), Is.EqualTo(new[] {
      66, 68, 32, 67, 4, 66, 32, 67, 2, 0, 65, 32,
    }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Screen_GivenHiddenGraphicsPage_WhenPrinting_ThenDoesNotDrawOnVisiblePage(bool optimize) {
    const string source = """
      SCREEN 7,0,1,0
      LOCATE 1,1
      PRINT "X";
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      n%=0
      FOR y%=0 TO 7
      FOR x%=0 TO 7
      IF POINT(x%,y%)<>0 THEN n%=1
      NEXT x%
      NEXT y%
      PRINT #1,n%;CSRLIN;POS(0)
      DEF SEG = &H40
      PRINT #1,PEEK(&H62)
      DEF SEG
      SCREEN 7,0,0,0
      n%=0
      FOR y%=0 TO 7
      FOR x%=0 TO 7
      IF POINT(x%,y%)<>0 THEN n%=1
      NEXT x%
      NEXT y%
      PRINT #1,n%
      CLOSE #1
      END
      """;
    Assert.That(Run(source, optimize, Dialect.Qb45, console: true), Is.EqualTo(new[] { 1, 1, 2, 0, 0 }));
  }
}
