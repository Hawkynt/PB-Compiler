using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class SaturatingPackTests {

  private static string Program(string directives, string clamp, int n = 103, bool signed = false) => $"""
    {directives}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    DIM src%(1 TO {n}), dst(0 TO {n + 1}) AS {(signed ? "SBYTE" : "BYTE")}
    DIM i%, v%
    v% = 0
    dst(0) = 42 : dst({n + 1}) = 43
    FOR i% = 1 TO {n}
      src%(i%) = Opaque%(i% * 37 - 160)
    NEXT
    src%(1) = Opaque%(-32768)
    src%(2) = Opaque%(32767)
    src%(3) = Opaque%(-41)
    src%(4) = Opaque%(-40)
    src%(5) = Opaque%(-39)
    src%(6) = Opaque%(214)
    src%(7) = Opaque%(215)
    src%(8) = Opaque%(216)
    FOR i% = 1 TO {n}
      v% = src%(i%) + 40
      {clamp}
      dst(i%) = v%
    NEXT
    PRINT i%;
    FOR i% = 0 TO {n + 1}
      PRINT CINT(dst(i%));
    NEXT
    PRINT
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """;

  private const string _MINMAX = "v% = MIN%(255, MAX%(0, v%))";
  private const string _IFS = "IF v% > 255 THEN v% = 255\nIF v% < 0 THEN v% = 0";
  private const string _SELECT = "SELECT CASE v%\nCASE > 255\n  v% = 255\nCASE < 0\n  v% = 0\nEND SELECT";

  private static byte[] Compile(string source, string? expectedKernel = null, bool forbidKernel = false) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    if (expectedKernel is not null || forbidKernel) {
      var main = generator.BackendModuleForTesting?.FindFunction("main");
      Assert.That(main, Is.Not.Null);
      var calls = main!.AllInstructions.OfType<IrCall>().Select(call => call.Callee.Name).ToArray();
      if (forbidKernel)
        Assert.That(calls.Any(name => name.StartsWith("rt_packed16_pack_", StringComparison.Ordinal)
          || name.StartsWith("rt_packed8_", StringComparison.Ordinal)), Is.False, IrPrinter.Print(main));
      else
        Assert.That(calls, Does.Contain(expectedKernel), IrPrinter.Print(main));
    }
    return image;
  }

  private static bool Contains(byte[] image, params byte[] opcode)
    => Enumerable.Range(0, image.Length - opcode.Length + 1)
      .Any(i => image.AsSpan(i, opcode.Length).SequenceEqual(opcode));

  [TestCase(_MINMAX)]
  [TestCase(_IFS)]
  [TestCase(_SELECT)]
  public void GivenExactUnsignedClamp_WhenOptimized_ThenPackAndTailAgreeWithScalar(string clamp) {
    var packed = Compile(Program("$CPU 80586 MMX\n$OPTIMIZE SPEED", clamp), "rt_packed16_pack_unsigned");
    var scalar = Compile(Program("$CPU 80586 MMX\n$OPTIMIZE OFF", clamp));
    Assert.That(Contains(packed, 0x0F, 0x67, 0xC1), Is.True, "PACKUSWB MM0, MM1");
    Assert.That(Contains(packed, 0x0F, 0x77), Is.True, "EMMS");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [Test]
  public void GivenSse2_WhenOptimized_ThenUsesXmmPack() {
    var image = Compile(Program("$CPU 80586 SSE2\n$OPTIMIZE SPEED", _MINMAX), "rt_packed16_pack_unsigned");
    Assert.That(Contains(image, 0x66, 0x0F, 0x67, 0xC1), Is.True);
  }

  [Test]
  public void GivenSignedClamp_WhenOptimized_ThenSignedPackAgreesWithScalar() {
    const string clamp = "v% = MIN%(127, MAX%(-128, v%))";
    var packed = Compile(Program("$CPU 80586 MMX\n$OPTIMIZE SPEED", clamp, signed: true),
      "rt_packed16_pack_signed");
    var scalar = Compile(Program("$CPU 80586 MMX\n$OPTIMIZE OFF", clamp, signed: true));
    Assert.That(Contains(packed, 0x0F, 0x63, 0xC1), Is.True);
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase(false, 40, 0xDC, "rt_packed8_addsat_unsigned")]
  [TestCase(false, -40, 0xD8, "rt_packed8_subsat_unsigned")]
  [TestCase(true, 40, 0xEC, "rt_packed8_addsat_signed")]
  [TestCase(true, -40, 0xE8, "rt_packed8_subsat_signed")]
  public void GivenWidenedByteArithmetic_WhenOptimized_ThenSaturatesAndAgreesWithScalar(
      bool signed, int addend, int opcode, string kernel) {
    var type = signed ? "SBYTE" : "BYTE";
    var lower = signed ? -128 : 0;
    var upper = signed ? 127 : 255;
    string Source(string optimize) => $"""
      $CPU 80586 MMX
      {optimize}
      DECLARE FUNCTION Opaque%(BYVAL v%)
      DIM src(1 TO 103) AS {type}
      DIM dst(0 TO 104) AS {type}
      DIM i%, v%
      dst(0) = 42 : dst(104) = 43
      FOR i% = 1 TO 103
        src(i%) = Opaque%((i% * 37 AND 255) + {lower})
      NEXT
      src(1) = {lower} : src(2) = {upper}
      FOR i% = 1 TO 103
        v% = src(i%)
        v% = v% + ({addend})
        v% = MIN%({upper}, MAX%({lower}, v%))
        dst(i%) = v%
      NEXT
      PRINT i%;
      FOR i% = 0 TO 104
        PRINT CINT(dst(i%));
      NEXT
      PRINT
      END
      FUNCTION Opaque%(BYVAL v%) NOINLINE
        ! nop
        Opaque% = v%
      END FUNCTION
      """;
    var packed = Compile(Source("$OPTIMIZE SPEED"), kernel);
    var scalar = Compile(Source("$OPTIMIZE OFF"));
    Assert.That(Contains(packed, 0x0F, (byte)opcode, 0xC2), Is.True);
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [TestCase("$CPU 80586\n$OPTIMIZE SPEED", _MINMAX)]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE OFF", _MINMAX)]
  [TestCase("$CPU 80586 MMX\n$OPTIMIZE SPEED", "v% = MIN%(254, MAX%(0, v%))")]
  public void GivenIneligibleClamp_WhenCompiled_ThenDoesNotPack(string directives, string clamp) {
    var image = Compile(Program(directives, clamp), forbidKernel: true);
    Assert.That(Contains(image, 0x0F, 0x67, 0xC1), Is.False);
  }
}
