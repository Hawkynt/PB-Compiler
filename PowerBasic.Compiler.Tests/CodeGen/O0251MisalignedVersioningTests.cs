using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class O0251MisalignedVersioningTests {

  private static byte[] Compile(string feature, string optimize = "SPEED", int count = 103)
    => CompileProgram(feature, optimize, count).Image;

  private static (byte[] Image, CodeGenerator Generator) CompileProgram(string feature, string optimize, int count) {
    var source = AutoVectorizeTests.Loop($"$CPU 80586 {feature}\n$OPTIMIZE {optimize}", n: count);
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return (image, generator);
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
    var image = Compile("AVX512BW");   // packed 16-bit ZMM kernels need AVX512BW (O0147)
    Assert.Multiple(() => {
      Assert.That(Contains(image, 0xA9, 0x3F, 0x00), Is.True, "TEST AX, 63");
      Assert.That(Contains(image, 0x8C, 0xDA), Is.True, "MOV DX, DS");
      Assert.That(Contains(image, 0x62, 0xF1, 0x7D, 0x48, 0x6F, 0x07), Is.True);
      Assert.That(Contains(image, 0x62, 0xF1, 0x7D, 0x48, 0x7F, 0x05), Is.True);
      Assert.That(Contains(image, 0x62, 0xF1, 0x7E, 0x48, 0x6F, 0x07), Is.True);
      Assert.That(Contains(image, 0x62, 0xF1, 0x7E, 0x48, 0x7F, 0x05), Is.True);
    });
  }

  [TestCase("OFF", 103, false)]
  [TestCase("SPEED", 4, false)]
  [TestCase("SPEED", 103, true)]
  public void GivenOptimizationModeAndTripCount_WhenCompiled_ThenOnlyEligibleLoopsCallPackedKernel(
      string optimize, int count, bool eligible) {
    var (image, generator) = CompileProgram("SSE2", optimize, count);
    var main = generator.BackendModuleForTesting?.FindFunction("main");
    Assert.That(main, Is.Not.Null, "the program must lower through the production backend");
    // OFF emits the entire runtime, including unused packed kernels. Check the caller instead.
    // With a remainder over proven disjoint arrays, O0255's overlapping tail wins at full width.
    var calls = main!.AllInstructions.OfType<IrCall>().Count(call => call.Callee is IrFunction {
      Name: "rt_packed16_add" or "rt_packed16_add_aligned" or "rt_packed16_add_overlap" });
    Assert.That(calls, Is.EqualTo(eligible ? 1 : 0));
    if (eligible || optimize == "SPEED")
      Assert.That(Contains(image, 0x66, 0x0F, 0x6F, 0x07), Is.EqualTo(eligible));
  }

  [TestCase(16, 1, 0, 16, 32, true)]
  [TestCase(16, 1, 2, 16, 32, false)]
  [TestCase(16, 1, 0, 18, 32, false)]
  [TestCase(16, 1, 0, 16, 34, false)]
  [TestCase(32, 0, 0, 32, 64, true)]
  [TestCase(32, 1, 0, 32, 64, false)]
  [TestCase(32, 1, 16, 48, 80, true)]
  [TestCase(32, 1, 16, 32, 80, false)]
  [TestCase(64, 3, 16, 80, 144, true)]
  [TestCase(64, 3, 16, 80, 128, false)]
  [TestCase(64, 2, 32, 96, 160, true)]
  [TestCase(64, 2, 32, 96, 161, false)]
  [TestCase(64, 65535, 16, 80, 144, true)]
  public void GivenSegmentAndOffsets_WhenExecutingAlignmentGuard_ThenSelectsTheLinearAlignment(
      int width, int segment, int left, int right, int destination, bool aligned) {
    var asm = new Assembler();
    asm.Mov(Reg.AX, segment);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.BX, left);
    asm.Mov(Reg.SI, right);
    asm.Mov(Reg.DI, destination);
    DosRuntime.EmitPackedAlignmentTest(asm, width);
    var unaligned = asm.DefineLabel();
    asm.Jnz(unaligned);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(unaligned);
    asm.Mov(Reg.AX, 0x4C01);
    asm.Int(0x21);

    Assert.That(Cpu8086.Run(asm.ToArray()).ExitCode, Is.EqualTo(aligned ? 0 : 1));
  }
}
