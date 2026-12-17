using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class O0265VectorLaneCoalescingTests {

  private static string Loop(string feature, string objective, int n = 103, string destination = "c%(i%)")
    => AutoVectorizeTests.Loop($"$CPU 80586 {feature}\n$OPTIMIZE {objective}", "*", n,
        destination + " = a%(i%) * b%(i%) + d%(i%)")
      .Replace($"c%(1 TO {n})", $"c%(1 TO {n}), d%(1 TO {n})")
      .Replace("b%(i%) = Opaque%(i% * 101 + 7)", "b%(i%) = Opaque%(i% * 101 + 7)\n  d%(i%) = Opaque%(i% * 19 - 200)");

  private static (byte[] Image, bool Selected) Compile(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var selected = generator.BackendModuleForTesting?.FindFunction("main")?.Blocks
      .SelectMany(block => block.Instructions).OfType<IrCall>()
      .Any(call => call.Callee is IrFunction { Name: "rt_packed16_madd" }) == true;
    return (image, selected);
  }

  private static bool Contains(byte[] image, params byte[] bytes)
    => image.AsSpan().IndexOf(bytes) >= 0;

  [TestCase("MMX")]
  [TestCase("SSE2")]
  [TestCase("AVX2")]
  [TestCase("AVX512BW")]   // word EVEX lanes need AVX-512BW, not AVX-512F alone
  public void Compile_GivenSingleUseProduct_ThenBothOperationsUseTheSameVector(string feature) {
    var (image, selected) = Compile(Loop(feature, "SPEED"));
    Assert.That(selected, Is.True, "the loop must select the coalesced kernel");
    var (multiply, add) = feature switch {
      "MMX" => (new byte[] { 0x0F, 0xD5, 0x04 }, new byte[] { 0x0F, 0xFD, 0x07 }),
      "SSE2" => (new byte[] { 0x66, 0x0F, 0xD5, 0xC1 }, new byte[] { 0x66, 0x0F, 0xFD, 0xC1 }),
      "AVX2" => (new byte[] { 0xC5, 0xFD, 0xD5, 0x04 }, new byte[] { 0xC5, 0xFD, 0xFD, 0x07 }),
      _ => (new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xD5, 0x04 },
            new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xFD, 0x07 }),
    };
    Assert.Multiple(() => {
      Assert.That(Contains(image, multiply), Is.True, "multiply into vector zero");
      Assert.That(Contains(image, add), Is.True, "add consumes vector zero without a copy");
    });
  }

  [TestCase(100)]
  [TestCase(103)]
  public void Execute_GivenWholeVectorsAndTail_ThenOutputMatchesScalar(int n) {
    var packed = Compile(Loop("MMX", "SPEED", n));
    var scalar = Compile(Loop("MMX", "OFF", n));
    Assert.That(packed.Selected, Is.True);
    Assert.That(scalar.Selected, Is.False);
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(packed.Image)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar.Image))));
  }

  [Test]
  public void Compile_GivenShiftedDestination_ThenKeepsScalarLoop() {
    var source = Loop("MMX", "SPEED", 103, "a%(i% + 1)")
      .Replace("a%(1 TO 103)", "a%(1 TO 104)")
      .Replace("s% = (s% XOR c%(i%))", "s% = (s% XOR a%(i%))")
      .Replace("PRINT s%; c%(1); c%(103)", "PRINT s%; a%(1); a%(104)");
    Assert.That(Compile(source).Selected, Is.False);
  }
}
