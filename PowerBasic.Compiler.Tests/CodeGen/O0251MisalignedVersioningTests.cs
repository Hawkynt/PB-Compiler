using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class O0251MisalignedVersioningTests {

  private static byte[] Compile(string feature, string optimize = "SPEED", int count = 103) {
    var source = AutoVectorizeTests.Loop($"$CPU 80586 {feature}\n$OPTIMIZE {optimize}", n: count);
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return image;
  }

  private static bool Contains(byte[] image, params byte[] bytes)
    => image.AsSpan().IndexOf(bytes) >= 0;

  [Test]
  public void GivenUnknownAlignment_WhenSse2Vectorizes_ThenBothPathsAreSafe() {
    var image = Compile("SSE2");
    Assert.Multiple(() => {
      Assert.That(Contains(image, 0xA9, 0x0F, 0x00), Is.True, "TEST AX, 15");
      Assert.That(Contains(image, 0x66, 0x0F, 0x6F, 0x07), Is.True, "MOVDQA XMM0, [BX]");
      Assert.That(Contains(image, 0x66, 0x0F, 0x7F, 0x05), Is.True, "MOVDQA [DI], XMM0");
      Assert.That(Contains(image, 0xF3, 0x0F, 0x6F, 0x07), Is.True, "MOVDQU XMM0, [BX]");
      Assert.That(Contains(image, 0xF3, 0x0F, 0x6F, 0x0C), Is.True, "MOVDQU XMM1, [SI]");
      Assert.That(Contains(image, 0x66, 0x0F, 0xFD, 0xC1), Is.True, "PADDW XMM0, XMM1");
      Assert.That(Contains(image, 0xF3, 0x0F, 0x7F, 0x05), Is.True, "MOVDQU [DI], XMM0");
    });
  }

  [Test]
  public void GivenUnknownAlignment_WhenAvx2Vectorizes_ThenBothMoveFormsAreEmitted() {
    var image = Compile("AVX2");
    Assert.Multiple(() => {
      Assert.That(Contains(image, 0xA9, 0x1F, 0x00), Is.True, "TEST AX, 31");
      Assert.That(Contains(image, 0x8C, 0xDA), Is.True, "MOV DX, DS: the segment contributes to linear alignment");
      Assert.That(Contains(image, 0xC5, 0xFD, 0x6F, 0x07), Is.True);
      Assert.That(Contains(image, 0xC5, 0xFD, 0x7F, 0x05), Is.True);
      Assert.That(Contains(image, 0xC5, 0xFE, 0x6F, 0x07), Is.True);
      Assert.That(Contains(image, 0xC5, 0xFE, 0x7F, 0x05), Is.True);
    });
  }

  [Test]
  public void GivenUnknownAlignment_WhenAvx512Vectorizes_ThenBothMoveFormsAreEmitted() {
    var image = Compile("AVX512");
    Assert.Multiple(() => {
      Assert.That(Contains(image, 0xA9, 0x3F, 0x00), Is.True, "TEST AX, 63");
      Assert.That(Contains(image, 0x8C, 0xDA), Is.True, "MOV DX, DS");
      Assert.That(Contains(image, 0x62, 0xF1, 0x7D, 0x48, 0x6F, 0x07), Is.True);
      Assert.That(Contains(image, 0x62, 0xF1, 0x7D, 0x48, 0x7F, 0x05), Is.True);
      Assert.That(Contains(image, 0x62, 0xF1, 0x7E, 0x48, 0x6F, 0x07), Is.True);
      Assert.That(Contains(image, 0x62, 0xF1, 0x7E, 0x48, 0x7F, 0x05), Is.True);
    });
  }

  [TestCase("OFF", 103)]
  [TestCase("SPEED", 4)]
  public void GivenIneligibleLoop_WhenCompiled_ThenNoAlignedKernel(string optimize, int count) {
    Assert.That(Contains(Compile("SSE2", optimize, count), 0x66, 0x0F, 0x6F, 0x07), Is.False);
  }
}
