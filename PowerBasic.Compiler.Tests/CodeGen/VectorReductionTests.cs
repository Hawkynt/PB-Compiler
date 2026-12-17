using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class VectorReductionTests {

  private static (byte[] Image, bool Packed) Compile(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var main = generator.BackendModuleForTesting?.FindFunction("main");
    Assert.That(main, Is.Not.Null);
    var packed = main!.AllInstructions.OfType<IrCall>()
      .Any(call => call.Callee is IrFunction { Name: "rt_packed16_sum" });
    return (image, packed);
  }

  private static string Loop(string feature, string optimization, int n, string extra = "",
      string body = "s% = s% + a%(i%)") => $"""
    $CPU 80586 {feature}
    $OPTIMIZE {optimization}
    {extra}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    DIM a%(1 TO {n}), i%, s%
    FOR i% = 1 TO {n}
      a%(i%) = Opaque%(i% * 311 - 900)
    NEXT
    s% = Opaque%(1234)
    FOR i% = 1 TO {n}
      {body}
    NEXT
    PRINT s%; i%
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """;

  [TestCase(20)]
  [TestCase(100)]
  [TestCase(101)]
  [TestCase(102)]
  [TestCase(103)]
  public void Execute_GivenWordSumWithSeedAndWrap_ThenMatchesScalar(int n) {
    var packed = Compile(Loop("MMX", "SPEED", n));
    var scalar = Compile(Loop("MMX", "OFF", n));
    Assert.That(packed.Packed, Is.True);
    Assert.That(scalar.Packed, Is.False);
    var packedOutput = DosBoxRunner.RunMmx(packed.Image);
    var scalarOutput = DosBoxRunner.RunMmx(scalar.Image);
    var expectedSum = unchecked((short)(1234 + Enumerable.Range(1, n).Sum(i => i * 311 - 900)));
    Assert.Multiple(() => {
      Assert.That(packedOutput, Is.EqualTo(scalarOutput), "stdout must be identical without normalization");
      Assert.That(packedOutput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { expectedSum.ToString(System.Globalization.CultureInfo.InvariantCulture),
          (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) }));
    });
  }

  [TestCase("SSE2", new byte[] { 0x66, 0x0F, 0xFD, 0xC1 })]
  [TestCase("AVX2", new byte[] { 0xC5, 0xFD, 0xFD, 0xC1 })]
  [TestCase("AVX512F", new byte[] { 0xC5, 0xFD, 0xFD, 0xC1 })]
  [TestCase("AVX512BW", new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xFD, 0xC1 })]
  public void Compile_GivenWiderTarget_ThenEmitsPackedAdd(string feature, byte[] opcode) {
    var result = Compile(Loop(feature, "SPEED", 103));
    Assert.That(result.Packed, Is.True);
    Assert.That(Enumerable.Range(0, result.Image.Length - opcode.Length + 1)
      .Any(i => result.Image.AsSpan(i, opcode.Length).SequenceEqual(opcode)), Is.True);
    if (feature == "AVX512F")
      Assert.That(Enumerable.Range(0, result.Image.Length - 5 + 1)
        .Any(i => result.Image.AsSpan(i, 5).SequenceEqual(new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xFD })), Is.False);
  }

  [TestCase("", "SPEED", 100, "", "s% = s% + a%(i%)")]
  [TestCase("MMX", "OFF", 100, "", "s% = s% + a%(i%)")]
  [TestCase("MMX", "SPEED", 4, "", "s% = s% + a%(i%)")]
  [TestCase("MMX", "SPEED", 100, "$ERROR OVERFLOW ON", "s% = s% + a%(i%)")]
  [TestCase("MMX", "SPEED", 100, "", "s% = s% - a%(i%)")]
  [TestCase("MMX", "SPEED", 100, "", "s% = s% + a%(i%) : PRINT s%")]
  [TestCase("MMX", "SPEED", 100, "", "s% = s% + a%(1)")]
  public void Compile_GivenIneligibleLoop_ThenKeepsScalar(string feature, string optimization, int n,
      string extra, string body) {
    Assert.That(Compile(Loop(feature, optimization, n, extra, body)).Packed, Is.False);
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  // Only common BASIC syntax: the same reduction must also work on targets without SIMD.
  private const string _PORTABLE_SUM = """
    10 DIM A%(103)
    20 FOR I% = 1 TO 103
    30 A%(I%) = I% - 50
    40 NEXT I%
    50 S% = 1234
    60 FOR I% = 1 TO 103
    70 S% = S% + A%(I%)
    80 NEXT I%
    90 PRINT S%
    100 PRINT I%
    110 END
    """;

  [TestCaseSource(nameof(_allDialects))]
  public void Execute_GivenAnyDialect_ThenBothOptimizerModesPreserveTheReduction(Dialect dialect) {
    (string Output, int ExitCode) Run(bool optimize) {
      var unit = Parser.Parse(Lexer.Tokenize(_PORTABLE_SUM, "T.BAS", dialect), "T.BAS", dialect);
      var model = Binder.Bind(unit, dialect);
      Assert.That(model.Errors, Is.Empty, $"{dialect} bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, $"{dialect} codegen: " + string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      return (result.Output, result.ExitCode);
    }

    var scalar = Run(false);
    var optimized = Run(true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(scalar), "stdout and exit code must match without normalization");
      Assert.That(scalar.ExitCode, Is.Zero);
      Assert.That(scalar.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "1440", "104" }));
    });
  }
}
