using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// pb36 bit-fields wider than 16 bits on DOS: a BIT * 33 lives in a QUAD container it shares with the
/// narrower fields after it, a BIT * 12 that no longer fits opens a WORD, and a BIT * 64 is a QUAD of
/// its own. Values read back at their full width, computed values are masked to the field's width,
/// and the PB 3.5 decompilation prints the same.
/// </summary>
[TestFixture]
public sealed class BitFieldRuntimeTests {

  private const string _WIDE = """
    TYPE W
      a AS BIT * 3
      big AS BIT * 33
      b AS BIT * 5
      mid AS BIT * 20
      c AS BIT * 12
      full AS BIT * 64
    END TYPE
    DIM w AS W
    DIM k AS LONG, q AS QUAD
    w.a = 7
    w.big = 4294967301
    w.b = 17
    w.mid = 1000000
    w.c = 4095
    PRINT w.a; w.big; w.b; w.mid; w.c; LEN(w)
    k = 12345
    w.big = k
    w.big = w.big * 1000000
    PRINT w.big; w.a; w.b; w.mid
    w.mid = k * 100
    PRINT w.mid; w.c; w.big
    w.a = w.a + 1
    w.b += 20
    PRINT w.a; w.b; w.big
    w.full = 1234567890123
    q = w.full
    PRINT q
    END
    """;

  /// <summary>
  /// 2^32 + 5 survives a 33-bit field; 12345 * 1000000 is masked to 33 bits (12345000000 - 2^33);
  /// 12345 * 100 to 20 bits; 7 + 1 wraps a BIT * 3 to 0 and 17 + 20 a BIT * 5 to 5. LEN is
  /// 1 (a) + 8 (big, b, mid) + 2 (c) + 8 (full).
  /// </summary>
  private const string _EXPECTED = """
    7  4294967301  17  1000000  4095  19
     3755065408  7  17  1000000
     185924  4095  3755065408
     0  5  3755065408
     1234567890123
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

  private static string Expected => DosBoxRunner.Normalize(_EXPECTED.ReplaceLineEndings("\n")).Trim();

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenWideBitFields_WhenWrittenAndRead_ThenValuesKeepTheirFullWidth(bool optimize)
    => Assert.That(Run(_WIDE, optimize), Is.EqualTo(Expected));

  [Test]
  public void Execute_GivenWideBitFieldsUnderDosBox_WhenWrittenAndRead_ThenValuesKeepTheirFullWidth() {
    if (DosBoxRunner.Executable is null)
      Assert.Ignore("DOSBox not available");
    // x86-16 PRINTs a QUAD through the x87 today, so its digits need the full 80-bit FPU (classic
    // DOSBox computes in doubles and prints 4294967296 for 2^32+5)
    FpuAssume.RequireExtendedPrecision();
    var output = DosBoxRunner.Normalize(DosBoxRunner.Run(Compile(_WIDE, Dialect.Pb36, optimize: false)));
    Assert.That(output.Trim(), Is.EqualTo(Expected));
  }

  /// <summary>The PB 3.5 decompilation spells the QUAD/WORD containers out and prints the same values.</summary>
  [Test]
  public void Decompile_GivenWideBitFields_WhenRecompiledAsPb35_ThenItPrintsTheSame() {
    var unit = Parser.Parse(Lexer.Tokenize(_WIDE, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var basic = PowerBasic35Emitter.Render(model, unit);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Contain("AS QUAD").And.Contain("AS WORD"), basic);
      Assert.That(Run(basic, optimize: false, Dialect.Pb35), Is.EqualTo(Expected), basic);
    });
  }
}
