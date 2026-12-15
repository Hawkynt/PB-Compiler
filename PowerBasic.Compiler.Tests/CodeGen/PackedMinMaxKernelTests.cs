using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class PackedMinMaxKernelTests {
  [Test]
  public void Execute_GivenScalarKernels_ThenAllLaneTypesMatchIndependentKnownAnswers() {
    var run = Cpu8086.Run(BuildImage(RuntimeTarget.Baseline));
    Assert.Multiple(() => {
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Output.Trim(), Is.EqualTo("OK"));
    });
  }

  [Test]
  public void Execute_GivenMmxKernels_ThenAllLaneTypesMatchIndependentKnownAnswers()
    => Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(BuildImage(RuntimeTarget.For("MMX")))).Trim(),
      Is.EqualTo("OK"));

  [TestCase("SSE2", new byte[] { 0x66, 0x0F, 0xEE, 0xC1 })]
  [TestCase("AVX2", new byte[] { 0xC5, 0xFD, 0xEE, 0xC1 })]
  [TestCase("AVX512F", new byte[] { 0xC5, 0xFD, 0xEE, 0xC1 })]
  [TestCase("AVX512BW", new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xEE, 0xC1 })]
  public void Emit_GivenTargetFeatures_ThenUsesLegalSignedWordMax(string cpu, byte[] opcode) {
    var asm = new Assembler();
    new DosRuntime { Target = RuntimeTarget.For(cpu) }.EmitProcedures(asm, name => name == "packed_minmax");
    var bytes = asm.ToArray();
    Assert.That(bytes.AsSpan().IndexOf(opcode), Is.GreaterThanOrEqualTo(0));
    if (cpu == "AVX512F")
      Assert.That(bytes.AsSpan().IndexOf(new byte[] { 0x62, 0xF1, 0x7D, 0x48, 0xEE, 0xC1 }),
        Is.EqualTo(-1), "AVX512F alone does not permit packed word min/max");
  }

  // This executes the actual runtime entries, not a second implementation of their vector logic.
  // SS differs from DS so a broken horizontal-fold stack address cannot accidentally pass.
  private static byte[] BuildImage(RuntimeTarget target) {
    var asm = new Assembler();
    var failed = asm.DefineLabel("failed");
    var okText = asm.DefineLabel("okText");
    var badText = asm.DefineLabel("badText");
    var data = new List<(Label Label, int Bytes, int[] Values)>();
    asm.Mov(Reg.AX, Reg.CS);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.BP, (Imm)0x1234);
    foreach (var (kind, bytes, minimum, maximum) in new (string, int, int, int)[] {
      ("8s", 1, -128, 127), ("8u", 1, 0, 255),
      ("16", 2, -32768, 32767), ("16u", 2, 0, 65535),
    }) {
      var middle = (minimum + maximum) / 2;
      var values = Enumerable.Range(0, 35).Select(i => middle + i % 9 - 4).ToArray();
      values[11] = maximum;
      values[32] = minimum;
      var label = asm.DefineLabel();
      data.Add((label, bytes, values));
      foreach (var isMax in new[] { false, true })
        foreach (var (count, seed) in new[] {
          (0, middle), (1, middle), (19, middle), (32, middle), (35, middle),
          (35, isMax ? maximum : minimum),
        }) {
          var expected = values.Take(count).Aggregate(seed, (a, v) => isMax ? Math.Max(a, v) : Math.Min(a, v));
          asm.Mov(Reg.SI, Imm.OffsetOf(label));
          asm.Mov(Reg.AX, (Imm)unchecked((ushort)seed));
          asm.Mov(Reg.CX, (Imm)count);
          asm.Call(asm.Lbl($"rt_packed{kind}_reduce_{(isMax ? "max" : "min")}"));
          asm.Cmp(bytes == 1 ? Reg.AL : Reg.AX,
            (Imm)(bytes == 1 ? unchecked((byte)expected) : unchecked((ushort)expected)));
          asm.J(Condition.NotEqual, failed);
          asm.Cmp(Reg.BP, (Imm)0x1234);
          asm.J(Condition.NotEqual, failed);
          asm.Cmp(Reg.SP, (Imm)1024);
          asm.J(Condition.NotEqual, failed);
        }
    }

    asm.Mov(Reg.DX, Imm.OffsetOf(okText));
    asm.Mov(Reg.AH, (Imm)9);
    asm.Int(0x21);
    asm.Mov(Reg.AX, (Imm)0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(failed);
    asm.Mov(Reg.DX, Imm.OffsetOf(badText));
    asm.Mov(Reg.AH, (Imm)9);
    asm.Int(0x21);
    asm.Mov(Reg.AX, (Imm)0x4C01);
    asm.Int(0x21);
    new DosRuntime { Target = target }.EmitProcedures(asm, name => name == "packed_minmax");
    foreach (var (label, bytes, values) in data) {
      asm.MarkLabel(label);
      if (bytes == 1)
        asm.Db(values.Select(v => unchecked((byte)v)).ToArray());
      else
        asm.Dw(values.Select(v => unchecked((ushort)v)).ToArray());
    }
    asm.MarkLabel(okText);
    asm.Db("OK$");
    asm.MarkLabel(badText);
    asm.Db("BAD$");
    var writer = new MzExeWriter(asm.ToArray());
    writer.SetStackAfterImage(1024);
    return writer.ToArray();
  }
}
