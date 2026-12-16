using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

[TestFixture]
public sealed class UdtBlockCopyTests {

  [TestCase("8086", false, false, false)]
  [TestCase("8086", true, true, false)]
  [TestCase("80286", true, true, false)]
  [TestCase("80386", false, false, false)]
  [TestCase("80386", true, false, true)]
  public void Emit_GivenTargetAndOptimizerMode_ThenUsesLegalTransferWidth(
      string cpu, bool optimize, bool words, bool dwords) {
    var asm = new Assembler();
    var runtime = new DosRuntime { Target = RuntimeTarget.For(cpu), EnableTargetOptimizations = optimize };
    runtime.EmitProcedures(asm, name => name == "memory");
    var bytes = asm.ToArray();

    Assert.Multiple(() => {
      Assert.That(bytes.AsSpan().IndexOf(new byte[] { 0xF3, 0xA5 }) >= 0, Is.EqualTo(words),
        "REP MOVSW");
      Assert.That(bytes.AsSpan().IndexOf(new byte[] { 0xF3, 0x66, 0xA5 }) >= 0, Is.EqualTo(dwords),
        "REP MOVSD");
      Assert.That(bytes.AsSpan().IndexOf(new byte[] { 0xF3, 0xA4 }), Is.GreaterThanOrEqualTo(0),
        "REP MOVSB baseline or tail");
    });
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(2)]
  [TestCase(3)]
  [TestCase(16)]
  [TestCase(17)]
  public void Copy_GivenOddOffsetsAndGuardBytes_ThenCopiesExactlyTheRequestedBytes(int count) {
    foreach (var optimize in new[] { false, true }) {
      var cpu = Cpu8086.Run(BuildCopy(count, optimize));
      Assert.That(cpu.ExitCode, Is.Zero, "copy must exhaust CX and advance SI/DI, restoring DS/ES");
      for (var i = 0; i < 20; ++i) {
        Assert.That(cpu.MemoryAt(0x8000, 0x100 + i), Is.EqualTo((byte)(i + 1)), "source unchanged");
        Assert.That(cpu.MemoryAt(0x9000, 0x100 + i),
          Is.EqualTo((byte)(i >= 1 && i <= count ? i + 1 : 0xCC)),
          $"destination byte {i}, size {count}, optimize {optimize}");
      }
    }
  }

  private static byte[] BuildCopy(int count, bool optimize) {
    var asm = new Assembler();
    var runtime = new DosRuntime { Target = RuntimeTarget.For("8086"), EnableTargetOptimizations = optimize };
    asm.Cld();
    asm.Mov(Reg.DX, 0x8000);
    asm.Mov(Reg.BX, 0x9000);
    asm.Mov(Reg.DS, Reg.DX);
    asm.Mov(Reg.ES, Reg.BX);
    asm.Mov(Reg.SI, 0x100);
    asm.Mov(Reg.DI, 0x100);
    for (var i = 0; i < 20; ++i) {
      asm.Mov(Mem.Byte(Reg.SI, i), (Imm)(i + 1));
      asm.Mov(Mem.Byte(Reg.DI, i).Es(), (Imm)0xCC);
    }

    asm.Mov(Reg.AX, 0x6000);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.AX, 0x7000);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Inc(Reg.SI);
    asm.Inc(Reg.DI);
    asm.Mov(Reg.CX, count);
    asm.Call(asm.Lbl("rt_memcpy"));

    var failed = asm.DefineLabel();
    asm.Cmp(Reg.SI, 0x101 + count);
    asm.Jne(failed);
    asm.Cmp(Reg.DI, 0x101 + count);
    asm.Jne(failed);
    asm.Cmp(Reg.CX, 0);
    asm.Jne(failed);
    asm.Mov(Reg.AX, Reg.DS);
    asm.Cmp(Reg.AX, 0x6000);
    asm.Jne(failed);
    asm.Mov(Reg.AX, Reg.ES);
    asm.Cmp(Reg.AX, 0x7000);
    asm.Jne(failed);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(failed);
    asm.Mov(Reg.AX, 0x4C01);
    asm.Int(0x21);
    runtime.EmitProcedures(asm, name => name == "memory");
    return asm.ToArray();
  }
}
