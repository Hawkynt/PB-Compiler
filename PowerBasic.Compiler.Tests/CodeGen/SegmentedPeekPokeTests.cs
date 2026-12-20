using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// pb36 segmented PEEK/POKE: <c>POKE seg:offset, v</c> and <c>PEEK(seg:offset)</c> name a segment for
/// that one access. The DEF SEG the program set before is the DEF SEG after, so a later plain
/// PEEK/POKE still reaches the last explicit DEF SEG.
///
/// <para>
/// The programs address one byte array through two segments: <c>S</c> = VARSEG of the array, and
/// <c>S + 16</c>, which is the same memory 256 bytes further on. A plain access with DEF SEG = S lands
/// in element <c>i</c>; the same offset under the segmented S + 16 lands in element <c>i + 256</c>, so
/// an access that leaked the wrong segment shows up as a byte in the other half of the array.
/// </para>
/// </summary>
[TestFixture]
public sealed class SegmentedPeekPokeTests {

  private const string _ARRAY = """
    DIM a(600) AS BYTE
    DIM s AS INTEGER, o AS INTEGER
    s = VARSEG(a(0))
    o = VARPTR(a(0))
    DEF SEG = s

    """;

  /// <summary>The user's scenario: a segmented POKE, then a plain POKE that must use DEF SEG = s.</summary>
  private const string _POKE_SCENARIO = _ARRAY + """
    POKE s + 16:o, 7
    POKE o + 1, 9
    PRINT a(256); a(1); a(257)
    END
    """;

  private const string _PEEK_SCENARIO = _ARRAY + """
    a(256) = 11
    a(2) = 22
    a(258) = 33
    PRINT PEEK(s + 16:o); PEEK(o + 2)
    END
    """;

  /// <summary>
  /// Hoisted reads, several segmented accesses in one statement, a plain PEEK inside a segmented POKE's
  /// value (it reads the PROGRAM's segment, evaluated before the switch), loops and a procedure.
  /// </summary>
  private const string _MIXED = _ARRAY + """
    DECLARE SUB Fill(BYVAL sg AS INTEGER, BYVAL at AS INTEGER)
    DIM i AS INTEGER, t AS INTEGER
    a(5) = 40
    FOR i = 0 TO 3
      POKE s + 16:o + i, PEEK(o + 5) + i
    NEXT
    t = PEEK(s + 16:o) + PEEK(s + 16:o + 3) * 2 + PEEK(o + 5)
    PRINT t; a(256); a(259); a(5)
    Fill s, o
    PRINT a(10); a(266)
    i = 0
    DO WHILE PEEK(s + 16:o + i) <> 0
      i = i + 1
    LOOP
    PRINT i; PEEK(o + 10)
    END

    SUB Fill(BYVAL sg AS INTEGER, BYVAL at AS INTEGER)
      POKE sg + 16:at + 10, 1
      POKE at + 10, 2
    END SUB
    """;

  private static SemanticModel Bind(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static byte[] Compile(string source, Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }

  private static string Run(string source, bool optimize, Dialect dialect = Dialect.Pb36)
    => DosBoxRunner.Normalize(Cpu8086.Run(Compile(source, dialect, optimize)).Output).Trim();

  private static string Decompile(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return PowerBasic35Emitter.Render(model, unit);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenSegmentedPoke_WhenAPlainPokeFollows_ThenItUsesTheLastDefSeg(bool optimize)
    => Assert.That(Run(_POKE_SCENARIO, optimize), Is.EqualTo("7  9  0"));

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenSegmentedPeek_WhenAPlainPeekFollows_ThenItUsesTheLastDefSeg(bool optimize)
    => Assert.That(Run(_PEEK_SCENARIO, optimize), Is.EqualTo("11  22"));

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenSegmentedAccessesInLoopsStatementsAndProcedures_ThenEachUsesItsOwnSegmentOnly(bool optimize)
    => Assert.That(Run(_MIXED, optimize), Is.EqualTo("166  40  43  40\n 2  1\n 4  2"));

  /// <summary>The same scenario on a real DOS machine: DOSBox, when one is installed.</summary>
  [Test]
  public void Execute_GivenSegmentedPokeUnderDosBox_WhenAPlainPokeFollows_ThenItUsesTheLastDefSeg() {
    if (DosBoxRunner.Executable is null)
      Assert.Ignore("DOSBox not available");
    var output = DosBoxRunner.Normalize(DosBoxRunner.Run(Compile(_POKE_SCENARIO + "\n", Dialect.Pb36, optimize: true)));
    Assert.That(output.Trim(), Is.EqualTo("7  9  0"));
  }

  /// <summary>
  /// The decompilation saves pbvDefSeg, switches, accesses and restores - and the pb35 program it
  /// produces prints what the pb36 original prints.
  /// </summary>
  [TestCase(_POKE_SCENARIO)]
  [TestCase(_PEEK_SCENARIO)]
  [TestCase(_MIXED)]
  public void Decompile_GivenSegmentedAccesses_WhenRecompiledAsPb35_ThenItPrintsTheSame(string source) {
    var basic = Decompile(source);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Contain("= pbvDefSeg"), "the program's segment is saved before the switch");
      Assert.That(basic, Does.Not.Contain(":o"), "no seg:offset form survives into pb35");
      Assert.That(Run(basic, optimize: false, Dialect.Pb35), Is.EqualTo(Run(source, optimize: false)), basic);
    });
  }

  /// <summary>
  /// A segmented POKE's value is computed BEFORE the switch, so a plain PEEK inside it reads the
  /// program's segment; the rendering puts it in a temp ahead of the DEF SEG.
  /// </summary>
  [Test]
  public void Decompile_GivenPlainPeekInsideSegmentedPokeValue_ThenItIsComputedBeforeTheSwitch() {
    var basic = Decompile("DEF SEG = &HB800\nPOKE &H4000:100, PEEK(5) + 1\nPOKE 0, 66\n").ReplaceLineEndings("\n");
    var lines = basic.Split('\n').Select(l => l.Trim()).ToList();
    var peek = lines.FindIndex(l => l.Contains("PEEK(5)"));
    var save = lines.FindIndex(l => l.EndsWith("= pbvDefSeg"));
    var restore = lines.FindLastIndex(l => l.StartsWith("DEF SEG = pbtmp"));
    Assert.Multiple(() => {
      Assert.That(peek, Is.GreaterThanOrEqualTo(0).And.LessThan(save), basic);
      Assert.That(lines.IndexOf("POKE 0, 66"), Is.GreaterThan(restore), basic);
    });
  }
}
