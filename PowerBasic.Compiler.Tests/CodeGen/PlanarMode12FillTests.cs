using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// Real-mode screen-12 solid fills compared with the existing BIOS pixel loop.
/// These tests read the same four VGA planes that direct ES:A000 stores modify.
/// </summary>
[TestFixture]
public sealed class PlanarMode12FillTests {
  private static Cpu8086 Execute(string body, bool optimize, string cpu = "") {
    var source = cpu + "\nSCREEN 12\n" + body + "\nEND\n";
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "PLANAR.BAS", Dialect.Pb36),
      "PLANAR.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, Container = DosContainer.Exe };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendDeclines, Is.Empty);
    return Cpu8086.Run(image);
  }

  [TestCase("", 0, 0, 639, 0, 15)]
  [TestCase("", 0, 0, 63, 47, 2)]
  [TestCase("", 3, 4, 17, 8, 5)]
  [TestCase("", 7, 10, 7, 11, 12)]
  [TestCase("", 8, 7, 15, 7, 1)]
  [TestCase("", 9, 20, 10, 20, 14)]
  [TestCase("", 639, 479, 639, 479, 3)]
  [TestCase("$CPU 80386", 3, 4, 17, 8, 5)]
  public void Execute_GivenInBoundsPlanarFill_ThenMatchesBiosAndBounds(
      string cpu, int x1, int y1, int x2, int y2, int color) {
    var body = $"""
      LINE ({x1},{y1})-({x2},{y2}),{color},BF
      PRINT POINT({x1},{y1});POINT({x2},{y2})
      """;
    var optimized = Execute(body, optimize: true, cpu);
    var faithful = Execute(body, optimize: false, cpu);
    Assert.Multiple(() => {
      Assert.That(optimized.Output, Is.EqualTo(faithful.Output));
      Assert.That(optimized.Output.Trim(), Does.Contain($"{color}  {color}"));
      Assert.That(optimized.PortWrites.Count(entry => entry.Port is 0x3CE or 0x3CF or 0x3C4 or 0x3C5),
        Is.GreaterThan(0), "optimized planar span must actually use VGA control registers");
      Assert.That(faithful.PortWrites.Count(entry => entry.Port is 0x3CE or 0x3CF or 0x3C4 or 0x3C5),
        Is.Zero, "the reference path must remain BIOS pixel drawing");
    });
  }

  [Test]
  public void Execute_GivenFullScreenPlanarFill_ThenAllScreenCornersAreCovered() {
    // Executing more than 300K individual BIOS pixel interrupts in the test
    // interpreter is costly. Smaller fixtures above compare both paths.
    const string body = """
      LINE (0,0)-(639,479),2,BF
      PRINT POINT(0,0);POINT(639,0);POINT(0,479);POINT(639,479)
      """;
    var optimized = Execute(body, true);
    Assert.That(optimized.Output.Trim(), Does.Contain("2  2  2  2"));
  }

  [TestCase("LINE (2,3)-(10,3),4,BF\nLINE (11,3)-(13,3),5,BF", "4  4  5  5")]
  [TestCase("LINE (31,3)-(8,1),9,BF", "9  9  9  9")]
  [TestCase("LINE (0,0)-(0,0),0,BF", "0  0  0  0")]
  public void Execute_GivenSeveralPlanarRects_ThenMatchesReference(
      string commands, string expected) {
    var body = commands + "\nPRINT POINT(8,3);POINT(10,3);POINT(11,3);POINT(13,3)";
    var optimized = Execute(body, true);
    var faithful = Execute(body, false);
    Assert.Multiple(() => {
      Assert.That(optimized.Output, Is.EqualTo(faithful.Output));
      Assert.That(optimized.Output.Trim(), Does.Contain(expected));
    });
  }

  [Test]
  public void Execute_GivenMaskedPlanarFill_ThenRetainsExistingNeighborColors() {
    const string body = """
      LINE (0,12)-(31,12),9,BF
      LINE (3,12)-(18,12),5,BF
      PRINT POINT(0,12);POINT(2,12);POINT(3,12);POINT(18,12);POINT(19,12);POINT(31,12)
      """;
    var optimized = Execute(body, true);
    var faithful = Execute(body, false);
    Assert.Multiple(() => {
      Assert.That(optimized.Output, Is.EqualTo(faithful.Output));
      Assert.That(optimized.Output.Trim(), Does.Contain("9  9  5  5  9  9"));
    });
  }

  [Test]
  public void Execute_GivenPreconfiguredVgaRegisters_ThenRestoresExactIndexedState() {
    const string body = """
      OUT &H3CE, 3: OUT &H3CF, 4
      OUT &H3CE, 8: OUT &H3CF, &H3C
      OUT &H3C4, 2: OUT &H3C5, 5
      LINE (3,12)-(18,13),5,BF
      OUT &H3CE, 3: PRINT INP(&H3CF);
      OUT &H3CE, 8: PRINT INP(&H3CF);
      OUT &H3C4, 2: PRINT INP(&H3C5)
      """;
    var optimized = Execute(body, true);
    var faithful = Execute(body, false);
    Assert.Multiple(() => {
      Assert.That(optimized.Output, Is.EqualTo(faithful.Output));
      Assert.That(optimized.Output.Trim(), Does.Contain("4  60  5"));
    });
  }

  private static int GraphicsControllerWrites(Cpu8086 cpu) => cpu.PortWrites.Count(entry => entry.Port is 0x3CE or 0x3CF);

  /// <summary>
  /// The bit mask is selected per column of boundary bytes, not per row (#983): a rectangle's
  /// Graphics Controller writes do not grow with its height, whether its ends are whole bytes or
  /// partial ones, one byte wide or several, and whatever its colour.
  /// </summary>
  [TestCase(8, 135, 11)]   // whole bytes at both ends: one bit mask for the middle
  [TestCase(3, 140, 11)]   // partial bytes at both ends: left, middle, right
  [TestCase(3, 140, 6)]
  [TestCase(9, 14, 5)]     // one partial byte
  [TestCase(5, 5, 12)]     // one column of one pixel
  [TestCase(6, 9, 2)]      // two partial bytes and no middle
  public void Execute_GivenPlanarRectanglesOfDifferentHeights_ThenTheGraphicsControllerWritesDoNotGrow(int x1, int x2,
      int color) {
    string Body(int y2) => $"""
      LINE ({x1},16)-({x2},{y2}),{color},BF
      PRINT POINT({x1},16);POINT({x2},{y2});POINT({x1 - 1},16);POINT({x2 + 1},{y2})
      """;
    // POINT reads the planes through the Graphics Controller too, so the count is taken without it
    string Fill(int y2) => $"LINE ({x1},16)-({x2},{y2}),{color},BF\nPRINT \"x\"";
    var one = GraphicsControllerWrites(Execute(Fill(16), true));
    var tall = GraphicsControllerWrites(Execute(Fill(47), true));
    Assert.Multiple(() => {
      Assert.That(Execute(Body(47), true).Output, Is.EqualTo(Execute(Body(47), false).Output));
      Assert.That(Execute(Body(16), true).Output, Is.EqualTo(Execute(Body(16), false).Output));
      Assert.That(tall, Is.EqualTo(one), "32 rows select the bit mask as often as one row");
      Assert.That(tall, Is.InRange(1, 30), "the saved and restored registers and at most three bit masks");
    });
  }

  [Test]
  public void Execute_GivenARectangleAcrossByteBoundaries_ThenEveryRowAndTheNeighboursMatchTheBiosFill() {
    const string body = """
      LINE (0,30)-(63,40),9,BF
      LINE (5,31)-(58,39),4,BF
      PRINT POINT(4,31);POINT(5,31);POINT(7,35);POINT(8,35);POINT(55,39);POINT(56,39);POINT(58,39);POINT(59,39);POINT(5,40)
      """;
    var optimized = Execute(body, true);
    var faithful = Execute(body, false);
    Assert.Multiple(() => {
      Assert.That(optimized.Output, Is.EqualTo(faithful.Output));
      Assert.That(optimized.Output.Trim(), Does.Contain("9  4  4  4  4  4  4  9  9"));
    });
  }

  [Test]
  public void Execute_GivenAnOffScreenRectangle_ThenNoGraphicsControllerRegisterIsSelected() {
    const string body = """
      LINE (700,500)-(760,530),3,BF
      PRINT "drawn"
      """;
    var optimized = Execute(body, true);
    Assert.Multiple(() => {
      Assert.That(optimized.Output, Is.EqualTo(Execute(body, false).Output));
      Assert.That(GraphicsControllerWrites(optimized), Is.Zero, "a clipped rectangle stays on the BIOS pixel path");
    });
  }

  [Test]
  [Category("Performance")]
  public void Measure_GivenPlanarRectangle_WhenOptimized_ThenRemovesPerPixelBiosDispatch() {
    const string body = """
      LINE (8,16)-(135,47),11,BF
      PRINT POINT(8,16);POINT(135,47);POINT(7,16);POINT(136,47)
      """;
    var optimized = Execute(body, true);
    var faithful = Execute(body, false);
    Assert.Multiple(() => {
      Assert.That(optimized.Output, Is.EqualTo(faithful.Output));
      Assert.That(optimized.ExecutedInstructions, Is.LessThan(faithful.ExecutedInstructions),
        "deterministic CPU instruction dispatch, not a physical VGA bus cycle estimate");
      Assert.That(optimized.PortWrites.Count(e => e.Port is 0x3CE or 0x3CF),
        Is.LessThan(100), "per-pixel register selection would destroy planar batching");
    });
  }
}
