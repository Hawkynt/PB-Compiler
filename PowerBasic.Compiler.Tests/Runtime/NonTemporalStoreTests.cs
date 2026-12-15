using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

[TestFixture]
public sealed class NonTemporalStoreTests {

  [TestCase(CpuTier.P6, CostObjective.Speed, 32768)]
  [TestCase(CpuTier.P6, CostObjective.Size, null)]
  [TestCase(CpuTier.P6, CostObjective.Balanced, null)]
  [TestCase(CpuTier.Pentium, CostObjective.Speed, null)]
  public void Cost_GivenTierAndObjective_ThenReturnsStreamingThreshold(
      CpuTier tier, CostObjective objective, int? threshold) =>
    Assert.That(new TargetCost(tier, objective).NonTemporalStoreThresholdBytes, Is.EqualTo(threshold));

  [Test]
  public void Encode_GivenSegmentedStreamingStore_ThenEmitsExactSse1Bytes() {
    var asm = new Assembler();
    asm.MovntpsTargetStore(Mem.At(Reg.DI).Es(), Reg.XMM0);
    asm.Sfence();
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0x26, 0x0F, 0x2B, 0x05, 0x0F, 0xAE, 0xF8 }));
  }

  [TestCase("80586 SSE", "SPEED", true)]
  [TestCase("SSE2", "SPEED", true)]
  [TestCase("AVX", "SPEED", true)]
  [TestCase("80686", "SPEED", false)]
  [TestCase("SSE", "SIZE", false)]
  [TestCase("SSE", "OFF", false)]
  public void Compile_GivenArrayAllocation_ThenOnlyPermittedTargetsEmitFencedStreaming(
      string cpu, string objective, bool expected) {
    var image = Compile(cpu, objective);
    var store = image.AsSpan().IndexOf(new byte[] { 0x26, 0x0F, 0x2B, 0x05 });
    var fence = image.AsSpan().IndexOf(new byte[] { 0x0F, 0xAE, 0xF8 });
    Assert.Multiple(() => {
      Assert.That(store >= 0, Is.EqualTo(expected));
      Assert.That(fence >= 0, Is.EqualTo(expected));
      if (expected)
        Assert.That(fence, Is.GreaterThan(store));
    });
  }

  [Test]
  public void Execute_GivenLegacyArrayInitialization_ThenBothModesAgree() {
    var baseline = Cpu8086.Run(Compile("8086", "OFF"));
    var optimized = Cpu8086.Run(Compile("8086", "SPEED"));
    Assert.Multiple(() => {
      Assert.That(baseline.ExitCode, Is.Zero);
      Assert.That(optimized.ExitCode, Is.Zero);
      Assert.That(baseline.Output.Trim(), Is.EqualTo("0"));
      Assert.That(optimized.Output, Is.EqualTo(baseline.Output));
    });
  }

  private static byte[] Compile(string cpu, string objective) {
    var source = $"""
      $CPU {cpu}
      $OPTIMIZE {objective}
      DIM a%()
      REDIM a%(0 TO 17000)
      PRINT a%(17000)
      END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return image;
  }
}
